// SMTC 隔离工作进程入口：在独立子进程与专用 STA 线程中独占 WindowsSmtcBackend 和全部 WinRT/COM 调用。
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading.Channels;
using System.Windows.Threading;

namespace AFMediaBar.Classes.Services.Media.Smtc;

/// <summary>响应父进程的 --smtc-worker 启动参数，通过命名管道转发 SMTC 操作与事件。</summary>
internal static class SmtcWorkerEntryPoint
{
    private static readonly TimeSpan _connectTimeout = TimeSpan.FromSeconds(5);

    internal static bool TryRun(string[] args, out int exitCode)
    {
        if (args.Length == 0 || !args.Any(arg => string.Equals(arg, SmtcWorkerProtocol.WorkerArgument, StringComparison.Ordinal)))
        {
            exitCode = 0;
            return false;
        }

        if (!SmtcWorkerProtocol.TryParseWorkerArguments(args, out var pipeName, out var parentPid))
        {
            exitCode = 2;
            return true;
        }

        try
        {
            exitCode = RunWorker(pipeName, parentPid);
        }
        catch (Exception)
        {
            exitCode = 1;
        }
        return true;
    }

    private static int RunWorker(string pipeName, int parentPid)
    {
        using var lifetime = new CancellationTokenSource();
        using var parentWatcher = StartParentWatcher(parentPid, lifetime);
        if (lifetime.IsCancellationRequested)
            return 0;

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            connectCts.CancelAfter(_connectTimeout);
            try
            {
                pipe.ConnectAsync(connectCts.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                return lifetime.IsCancellationRequested ? 0 : 3;
            }
        }

        // 所有 Windows.Media.Control 调用必须在同一个 STA 线程上串行执行。
        using var staHost = new WorkerStaHost();
        using var writeLock = new SemaphoreSlim(1, 1);
        // 通过单读者队列保序发送事件，并在退出时完整收尾，避免并发写入与 CTS/管道提前释放竞态。
        var eventChannel = Channel.CreateUnbounded<SmtcBackendEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        void EnqueueEvent(SmtcBackendEvent value)
        {
            if (!lifetime.IsCancellationRequested)
                eventChannel.Writer.TryWrite(value);
        }

        var eventWriterTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var value in eventChannel.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
                {
                    await writeLock.WaitAsync(lifetime.Token).ConfigureAwait(false);
                    try
                    {
                        await SmtcWorkerProtocol.WriteFrameAsync(pipe, SmtcWorkerProtocol.EncodeEvent(value), lifetime.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            }
        });

        staHost.Changed += EnqueueEvent;
        try
        {
            RunLoopAsync(pipe, staHost, writeLock, lifetime).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            staHost.Changed -= EnqueueEvent;
            eventChannel.Writer.TryComplete();
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            try { eventWriterTask.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
            try { staHost.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }

        return 0;
    }

    private static async Task RunLoopAsync(
        Stream pipe,
        WorkerStaHost staHost,
        SemaphoreSlim writeLock,
        CancellationTokenSource lifetime)
    {
        while (!lifetime.IsCancellationRequested)
        {
            var frame = await SmtcWorkerProtocol.ReadFrameAsync(pipe, lifetime.Token).ConfigureAwait(false);
            if (frame is null)
                break;
            if (frame.Kind != SmtcWorkerFrameKind.Request)
                continue;

            var request = SmtcWorkerProtocol.DecodeRequest(frame);
            var (response, artwork) = await staHost.HandleAsync(request, lifetime.Token).ConfigureAwait(false);

            await writeLock.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                await SmtcWorkerProtocol.WriteFrameAsync(
                    pipe,
                    SmtcWorkerProtocol.EncodeResponse(frame.RequestId, response, artwork),
                    lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }

            if (request.Operation == SmtcWorkerOperation.Stop)
                break;
        }
    }

    private static IDisposable? StartParentWatcher(int parentPid, CancellationTokenSource lifetime)
    {
        try
        {
            var parent = Process.GetProcessById(parentPid);
            if (parent.HasExited)
            {
                parent.Dispose();
                lifetime.Cancel();
                return null;
            }

            parent.EnableRaisingEvents = true;
            void OnExited(object? _, EventArgs __) => lifetime.Cancel();
            parent.Exited += OnExited;
            if (parent.HasExited)
                lifetime.Cancel();
            return new ParentWatcherSubscription(parent, OnExited);
        }
        catch (Exception)
        {
            lifetime.Cancel();
            return null;
        }
    }

    private sealed class ParentWatcherSubscription(Process process, EventHandler exitedHandler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { process.Exited -= exitedHandler; } catch (Exception) { }
            try { process.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>子进程内独享的 STA 消息循环与串行闸门；仅此处实例化 WindowsSmtcBackend。</summary>
    private sealed class WorkerStaHost : IDisposable
    {
        private readonly Thread _thread;
        private readonly Dispatcher _dispatcher;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private WindowsSmtcBackend? _backend;
        private int _disposed;

        internal event Action<SmtcBackendEvent>? Changed;

        internal WorkerStaHost()
        {
            Dispatcher? dispatcher = null;
            using var ready = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var backend = new WindowsSmtcBackend();
                backend.Changed += value => Changed?.Invoke(value);
                _backend = backend;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "AF SMTC Worker STA"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
            _dispatcher = dispatcher ?? throw new InvalidOperationException("SMTC worker dispatcher was not created.");
        }

        internal Task<(SmtcWorkerResponse Response, byte[]? Artwork)> HandleAsync(
            SmtcWorkerRequest request,
            CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<(SmtcWorkerResponse, byte[]?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = _dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    // 不能使用 ConfigureAwait(false)，否则锁竞争后会在 MTA 线程池线程上调用 WinRT SMTC。
                    await _gate.WaitAsync(cancellationToken);
                    try
                    {
                        var backend = _backend ?? throw new ObjectDisposedException(nameof(WorkerStaHost));
                        switch (request.Operation)
                        {
                            case SmtcWorkerOperation.Start:
                                await backend.StartAsync(cancellationToken);
                                // 预热一次会话列表，确保随后直接读取已知会话时内部映射就绪。
                                _ = await backend.GetSessionsAsync(cancellationToken);
                                tcs.TrySetResult((new SmtcWorkerResponse(true), null));
                                break;
                            case SmtcWorkerOperation.Stop:
                                await backend.StopAsync();
                                tcs.TrySetResult((new SmtcWorkerResponse(true), null));
                                break;
                            case SmtcWorkerOperation.GetSessions:
                                var sessions = await backend.GetSessionsAsync(cancellationToken);
                                tcs.TrySetResult((new SmtcWorkerResponse(true, Sessions: sessions?.ToArray()), null));
                                break;
                            case SmtcWorkerOperation.Read when request.SessionId is { } sessionId:
                                var read = await backend.ReadAsync(sessionId, (SmtcReadScope)request.Scope, cancellationToken);
                                tcs.TrySetResult(read is null
                                    ? (new SmtcWorkerResponse(true), null)
                                    : (new SmtcWorkerResponse(true, Read: SmtcWorkerReadDto.FromModel(read)), read.Artwork));
                                break;
                            case SmtcWorkerOperation.Execute when request.SessionId is { } sessionId:
                                var ok = await backend.ExecuteAsync(sessionId, (SmtcCommand)request.Command, request.PositionSeconds, cancellationToken);
                                tcs.TrySetResult((new SmtcWorkerResponse(true, CommandResult: ok), null));
                                break;
                            case SmtcWorkerOperation.GetOsSessionCount:
                                var count = await backend.GetOsSessionCountAsync(cancellationToken);
                                tcs.TrySetResult((new SmtcWorkerResponse(true, OsSessionCount: count), null));
                                break;
                            case SmtcWorkerOperation.GetFocusedSessionId:
                                var focused = await backend.GetFocusedSessionIdAsync(cancellationToken);
                                tcs.TrySetResult((new SmtcWorkerResponse(true, FocusedSessionId: focused), null));
                                break;
                            case SmtcWorkerOperation.ReleaseSession when request.SessionId is { } sessionId:
                                backend.ReleaseSession(sessionId);
                                tcs.TrySetResult((new SmtcWorkerResponse(true), null));
                                break;
                            default:
                                tcs.TrySetResult((new SmtcWorkerResponse(false, "Invalid SMTC worker request."), null));
                                break;
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    tcs.TrySetResult((new SmtcWorkerResponse(false, exception.Message), null));
                }
            }));
            operation.Aborted += (_, _) => tcs.TrySetCanceled(cancellationToken);
            if (operation.Status == DispatcherOperationStatus.Aborted)
                tcs.TrySetCanceled(cancellationToken);
            return tcs.Task;
        }

        internal Task StopAsync()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _ = _dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        await _gate.WaitAsync();
                        try
                        {
                            if (_backend is not null)
                                await _backend.StopAsync();
                        }
                        finally
                        {
                            _gate.Release();
                        }
                    }
                    catch (Exception)
                    {
                    }
                    finally
                    {
                        done.TrySetResult();
                    }
                }));
            }
            catch (Exception)
            {
                done.TrySetResult();
            }
            return done.Task;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); } catch (Exception) { }
            try
            {
                if (_thread.Join(TimeSpan.FromSeconds(2)))
                    _gate.Dispose();
            }
            catch (Exception) { }
        }
    }
}
