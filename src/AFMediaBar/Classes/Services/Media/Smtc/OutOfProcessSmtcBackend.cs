// 进程外 SMTC 后端：通过命名管道驱动 --smtc-worker 子进程，崩溃后按退避熔断自动静默重建。
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AFMediaBar.Classes.Interop;

namespace AFMediaBar.Classes.Services.Media.Smtc;

internal interface ISmtcWorkerSession : IDisposable
{
    Stream Stream { get; }
    int? TryGetExitCode();
    Task GracefulStopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 隔离 Windows.Media.MediaControl.dll 的生产 SMTC 后端。
/// 主进程不加载系统 SMTC DLL；子进程异常退出时失败在途调用，并在后台按退避策略重建并发布 SessionsDirty。
/// </summary>
internal sealed class OutOfProcessSmtcBackend : ISmtcBackend, IDisposable
{
    private static readonly TimeSpan _connectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromMilliseconds(500);

    private readonly AppLogService? _log;
    private readonly Func<CancellationToken, Task<ISmtcWorkerSession>> _sessionFactory;
    private readonly SmtcWorkerRecoveryPolicy _recovery;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _reconnectLock = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<(SmtcWorkerResponse Response, byte[]? Artwork)>> _pending = new();

    private ISmtcWorkerSession? _session;
    private CancellationTokenSource? _sessionCts;
    private Task? _readLoopTask;
    private CancellationTokenSource? _reconnectCts;
    private Task? _reconnectTask;
    private int _nextRequestId;
    private int _sessionGeneration;
    private volatile bool _started;
    private volatile bool _stopping;
    private int _disposed;

    public event Action<SmtcBackendEvent>? Changed;

    internal OutOfProcessSmtcBackend(AppLogService? log = null)
        : this(ct => CreateProcessWorkerAsync(log, ct), log, TimeProvider.System)
    {
    }

    internal OutOfProcessSmtcBackend(
        Func<CancellationToken, Task<ISmtcWorkerSession>> sessionFactory,
        AppLogService? log = null,
        TimeProvider? timeProvider = null)
    {
        _sessionFactory = sessionFactory;
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _recovery = new SmtcWorkerRecoveryPolicy(_timeProvider);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopping = false;
            _recovery.Reset();
            if (_session is not null)
                return;
            await ConnectAndStartCoreAsync(cancellationToken, notifyDirty: false).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        _started = false;
        var pendingReconnect = CancelReconnect();
        if (pendingReconnect is not null)
        {
            try { await pendingReconnect.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await TearDownSessionCoreAsync(graceful: true, fromReadLoop: false).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<IReadOnlyList<SmtcBackendSession>?> GetSessionsAsync(CancellationToken cancellationToken)
    {
        var result = await TrySendRequestAsync(new SmtcWorkerRequest(SmtcWorkerOperation.GetSessions), cancellationToken).ConfigureAwait(false);
        return result?.Response.Success == true ? result.Value.Response.Sessions : null;
    }

    public async Task<SmtcBackendRead?> ReadAsync(string sessionId, SmtcReadScope scope, CancellationToken cancellationToken)
    {
        var result = await TrySendRequestAsync(
            new SmtcWorkerRequest(SmtcWorkerOperation.Read, SessionId: sessionId, Scope: (int)scope),
            cancellationToken).ConfigureAwait(false);
        if (result?.Response.Success != true || result.Value.Response.Read is not { } dto)
            return null;
        return dto.ToModel(result.Value.Artwork);
    }

    public async Task<bool> ExecuteAsync(string sessionId, SmtcCommand command, double? positionSeconds, CancellationToken cancellationToken)
    {
        var result = await TrySendRequestAsync(
            new SmtcWorkerRequest(SmtcWorkerOperation.Execute, SessionId: sessionId, Command: (int)command, PositionSeconds: positionSeconds),
            cancellationToken).ConfigureAwait(false);
        return result?.Response.Success == true && result.Value.Response.CommandResult;
    }

    public async Task<int> GetOsSessionCountAsync(CancellationToken cancellationToken)
    {
        var result = await TrySendRequestAsync(new SmtcWorkerRequest(SmtcWorkerOperation.GetOsSessionCount), cancellationToken).ConfigureAwait(false);
        return result?.Response.Success == true ? result.Value.Response.OsSessionCount : -1;
    }

    public async Task<string?> GetFocusedSessionIdAsync(CancellationToken cancellationToken)
    {
        var result = await TrySendRequestAsync(new SmtcWorkerRequest(SmtcWorkerOperation.GetFocusedSessionId), cancellationToken).ConfigureAwait(false);
        return result?.Response.Success == true ? result.Value.Response.FocusedSessionId : null;
    }

    public void ReleaseSession(string sessionId)
    {
        if (!_started || _stopping || string.IsNullOrEmpty(sessionId))
            return;
        // 接口为同步 void；后台尽力发送，失败或断管时新子进程天然不持有旧会话。
        _ = Task.Run(async () =>
        {
            try
            {
                await TrySendRequestAsync(new SmtcWorkerRequest(SmtcWorkerOperation.ReleaseSession, SessionId: sessionId), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var stoppedCleanly = false;
        try { stoppedCleanly = StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        if (stoppedCleanly)
        {
            _lifecycleLock.Dispose();
            _writeLock.Dispose();
        }
    }

    private async Task ConnectAndStartCoreAsync(CancellationToken cancellationToken, bool notifyDirty)
    {
        var session = await _sessionFactory(cancellationToken).ConfigureAwait(false);
        var generation = Interlocked.Increment(ref _sessionGeneration);
        var sessionCts = new CancellationTokenSource();
        _session = session;
        _sessionCts = sessionCts;
        _readLoopTask = Task.Run(() => ReadLoopAsync(session, generation, sessionCts.Token));

        try
        {
            var response = await SendRequestCoreAsync(
                session,
                new SmtcWorkerRequest(SmtcWorkerOperation.Start),
                cancellationToken).ConfigureAwait(false);
            if (!response.Response.Success)
                throw new InvalidOperationException(response.Response.Error ?? "SMTC worker failed to start.");
            _recovery.MarkHealthy();
            if (notifyDirty)
            {
                Raise(new SmtcBackendEvent(SmtcBackendEventKind.SessionsDirty, null));
                Raise(new SmtcBackendEvent(SmtcBackendEventKind.FocusedDirty, null));
            }
        }
        catch
        {
            await TearDownSessionCoreAsync(graceful: false).ConfigureAwait(false);
            throw;
        }
    }

    private async Task TearDownSessionCoreAsync(bool graceful, bool fromReadLoop = false)
    {
        var session = _session;
        var sessionCts = _sessionCts;
        var readLoop = _readLoopTask;
        _session = null;
        _sessionCts = null;
        _readLoopTask = null;

        FailAllPending(new IOException("SMTC worker stopped."));

        if (session is not null && graceful)
        {
            using var stopCts = new CancellationTokenSource(_stopTimeout);
            try
            {
                await _writeLock.WaitAsync(stopCts.Token).ConfigureAwait(false);
                try
                {
                    await SmtcWorkerProtocol.WriteFrameAsync(
                        session.Stream,
                        SmtcWorkerProtocol.EncodeRequest(0, new SmtcWorkerRequest(SmtcWorkerOperation.Stop)),
                        stopCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
                await session.GracefulStopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (sessionCts is not null)
        {
            try { sessionCts.Cancel(); } catch (Exception) { }
        }

        if (session is not null)
        {
            try { session.Dispose(); } catch (Exception) { }
        }

        if (!fromReadLoop && readLoop is not null)
        {
            try { await readLoop.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch (Exception) { }
        }

        sessionCts?.Dispose();
    }

    private async Task ReadLoopAsync(ISmtcWorkerSession session, int generation, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await SmtcWorkerProtocol.ReadFrameAsync(session.Stream, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                    break;

                switch (frame.Kind)
                {
                    case SmtcWorkerFrameKind.Response:
                        if (_pending.TryRemove(frame.RequestId, out var waiter))
                        {
                            var response = SmtcWorkerProtocol.DecodeResponse(frame);
                            waiter.TrySetResult((response, frame.BinaryPayload));
                        }
                        break;
                    case SmtcWorkerFrameKind.Event:
                        Raise(SmtcWorkerProtocol.DecodeEvent(frame));
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
        }

        if (generation == Volatile.Read(ref _sessionGeneration) && _started && !_stopping)
        {
            await HandleUnexpectedDisconnectAsync(session, generation).ConfigureAwait(false);
        }
    }

    private async Task HandleUnexpectedDisconnectAsync(ISmtcWorkerSession crashedSession, int generation)
    {
        using (var exitWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            try { await crashedSession.GracefulStopAsync(exitWaitCts.Token).ConfigureAwait(false); }
            catch (Exception) { }
        }
        var exitCode = crashedSession.TryGetExitCode();
        FailAllPending(new IOException("SMTC worker disconnected unexpectedly."));

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _sessionGeneration) || !_started || _stopping)
                return;
            await TearDownSessionCoreAsync(graceful: false, fromReadLoop: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        var decision = _recovery.RecordUnexpectedExit();
        var exitText = exitCode is { } code ? $"0x{unchecked((uint)code):X8}" : "unknown";
        if (!decision.ShouldRestart)
        {
            _log?.Error("SMTC", $"SMTC 子进程连续崩溃（exit={exitText}，窗口内第 {decision.FailuresInWindow} 次），已触发熔断停止自动重建。");
            return;
        }

        _log?.Warn("SMTC", $"SMTC 子进程异常退出（exit={exitText}，窗口内第 {decision.FailuresInWindow} 次），将在 {decision.Delay.TotalMilliseconds:F0} ms 后静默重建。");
        ScheduleReconnect(decision.Delay);
    }

    private void ScheduleReconnect(TimeSpan delay)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        lock (_reconnectLock)
        {
            if (!_started || _stopping)
            {
                cts.Dispose();
                return;
            }
            if (_reconnectCts is { } previous)
            {
                try { previous.Cancel(); } catch (Exception) { }
            }
            _reconnectCts = cts;
            _reconnectTask = Task.Run(() => RunReconnectAsync(cts, token, delay));
        }
    }

    private async Task RunReconnectAsync(CancellationTokenSource cts, CancellationToken token, TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _timeProvider, token).ConfigureAwait(false);
            if (!_started || _stopping || token.IsCancellationRequested)
                return;

            await _lifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_started || _stopping || _session is not null || token.IsCancellationRequested)
                    return;
                await ConnectAndStartCoreAsync(token, notifyDirty: true).ConfigureAwait(false);
                _log?.Info("SMTC", "SMTC 子进程已重建并恢复会话同步。");
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_started && !_stopping && !token.IsCancellationRequested)
            {
                var next = _recovery.RecordUnexpectedExit();
                if (next.ShouldRestart)
                {
                    _log?.Warn("SMTC", $"SMTC 子进程重建失败（窗口内第 {next.FailuresInWindow} 次），将在 {next.Delay.TotalMilliseconds:F0} ms 后重试。", exception);
                    ScheduleReconnect(next.Delay);
                }
                else
                {
                    _log?.Error("SMTC", $"SMTC 子进程重建连续失败（窗口内第 {next.FailuresInWindow} 次），已触发熔断。", exception);
                }
            }
        }
        finally
        {
            lock (_reconnectLock)
            {
                if (ReferenceEquals(_reconnectCts, cts))
                    _reconnectCts = null;
            }
            cts.Dispose();
        }
    }

    private Task? CancelReconnect()
    {
        lock (_reconnectLock)
        {
            if (_reconnectCts is { } cts)
            {
                _reconnectCts = null;
                try { cts.Cancel(); } catch (Exception) { }
            }
            return _reconnectTask;
        }
    }

    private async Task<(SmtcWorkerResponse Response, byte[]? Artwork)?> TrySendRequestAsync(
        SmtcWorkerRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = Volatile.Read(ref _session);
        if (!_started || _stopping || session is null)
            return null;

        try
        {
            return await SendRequestCoreAsync(session, request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<(SmtcWorkerResponse Response, byte[]? Artwork)> SendRequestCoreAsync(
        ISmtcWorkerSession session,
        SmtcWorkerRequest request,
        CancellationToken cancellationToken)
    {
        var requestId = Interlocked.Increment(ref _nextRequestId);
        var waiter = new TaskCompletionSource<(SmtcWorkerResponse, byte[]?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = waiter;

        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await SmtcWorkerProtocol.WriteFrameAsync(
                    session.Stream,
                    SmtcWorkerProtocol.EncodeRequest(requestId, request),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private void FailAllPending(Exception error)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var waiter))
                waiter.TrySetException(error);
        }
    }

    private void Raise(SmtcBackendEvent value)
    {
        if (_stopping || Volatile.Read(ref _disposed) != 0)
            return;
        try { Changed?.Invoke(value); }
        catch (Exception) { }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static async Task<ISmtcWorkerSession> CreateProcessWorkerAsync(AppLogService? log, CancellationToken cancellationToken)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("Cannot resolve current executable path for SMTC worker.");

        var pipeName = SmtcWorkerProtocol.CreatePipeName();
        var pipeSecurity = new PipeSecurity();
        using (var currentIdentity = WindowsIdentity.GetCurrent())
        {
            if (currentIdentity.User is { } currentUser)
                pipeSecurity.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        var pipe = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity);

        ChildProcessJob? job = null;
        Process? process = null;
        try
        {
            job = new ChildProcessJob();
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = SmtcWorkerProtocol.BuildWorkerArguments(pipeName, Environment.ProcessId),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start SMTC worker process.");
            if (!job.TryAssign(process))
                log?.Warn("SMTC", "未能将 SMTC 子进程加入 Job Object，改由父进程 PID 监听兜底退出。");

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            await pipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
            return new ProcessWorkerSession(pipe, process, job);
        }
        catch
        {
            try { pipe.Dispose(); } catch (Exception) { }
            try
            {
                if (process is not null && !process.HasExited)
                    process.Kill(entireProcessTree: false);
            }
            catch (Exception) { }
            try { process?.Dispose(); } catch (Exception) { }
            try { job?.Dispose(); } catch (Exception) { }
            throw;
        }
    }

    private sealed class ProcessWorkerSession(NamedPipeServerStream pipe, Process process, ChildProcessJob job) : ISmtcWorkerSession
    {
        private int _disposed;

        public Stream Stream => pipe;

        public int? TryGetExitCode()
        {
            try
            {
                return process.HasExited ? process.ExitCode : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public async Task GracefulStopAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (!process.HasExited)
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { pipe.Dispose(); } catch (Exception) { }
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: false);
            }
            catch (Exception) { }
            try { process.Dispose(); } catch (Exception) { }
            try { job.Dispose(); } catch (Exception) { }
        }
    }
}
