// 验证 SMTC 进程外协议编解码、恢复退避熔断、断管自动重建及 Job Object 结构体布局；快测不启动真实子进程。
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using AFMediaBar.Classes.Interop;
using AFMediaBar.Classes.Services.Media.Smtc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Media;

namespace AFMediaBar.Layout.Tests;

/// <summary>进程外 SMTC 隔离与崩溃自愈回归。</summary>
[TestClass]
public sealed class OutOfProcessSmtcBackendTests
{
    [TestMethod]
    public async Task ProtocolRoundTripsReadWithArtworkAndRejectsOversizedFrames()
    {
        var artwork = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var read = new SmtcBackendRead(
            new SmtcBackendMedia("Title", "Artist", "Album", IsVideo: false),
            new SmtcBackendPlayback(true, true, true, true, true, true, true, MediaPlaybackAutoRepeatMode.Track, 1.25, IsClosed: false, IsVideo: false, IsRepeatKnown: true),
            new SmtcBackendTimeline(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(42), new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero)),
            artwork);

        using var buffer = new MemoryStream();
        await SmtcWorkerProtocol.WriteFrameAsync(buffer, SmtcWorkerProtocol.EncodeResponse(7, new SmtcWorkerResponse(true, Read: SmtcWorkerReadDto.FromModel(read)), artwork), default);
        await SmtcWorkerProtocol.WriteFrameAsync(buffer, SmtcWorkerProtocol.EncodeEvent(new SmtcBackendEvent(SmtcBackendEventKind.PlaybackChanged, "chrome")), default);
        buffer.Position = 0;

        var responseFrame = await SmtcWorkerProtocol.ReadFrameAsync(buffer, default);
        Assert.IsNotNull(responseFrame);
        Assert.AreEqual(SmtcWorkerFrameKind.Response, responseFrame.Kind);
        Assert.AreEqual(7, responseFrame.RequestId);
        var decodedResponse = SmtcWorkerProtocol.DecodeResponse(responseFrame);
        Assert.IsTrue(decodedResponse.Success);
        Assert.IsNotNull(decodedResponse.Read);
        var decodedRead = decodedResponse.Read.ToModel(responseFrame.BinaryPayload);
        Assert.AreEqual("Title", decodedRead.Media.Title);
        Assert.AreEqual(MediaPlaybackAutoRepeatMode.Track, decodedRead.Playback.RepeatMode);
        Assert.AreEqual(TimeSpan.FromSeconds(42), decodedRead.Timeline.Position);
        CollectionAssert.AreEqual(artwork, decodedRead.Artwork);

        var eventFrame = await SmtcWorkerProtocol.ReadFrameAsync(buffer, default);
        Assert.IsNotNull(eventFrame);
        var decodedEvent = SmtcWorkerProtocol.DecodeEvent(eventFrame);
        Assert.AreEqual(SmtcBackendEventKind.PlaybackChanged, decodedEvent.Kind);
        Assert.AreEqual("chrome", decodedEvent.SessionId);

        using var oversized = new MemoryStream(BitConverter.GetBytes(SmtcWorkerProtocol.MaximumFrameBytes + 1));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => SmtcWorkerProtocol.ReadFrameAsync(oversized, default));
    }

    [TestMethod]
    public void WorkerArgumentsValidationEnforcesPipePrefixAndPositivePid()
    {
        var pipeName = SmtcWorkerProtocol.CreatePipeName();
        var args = SmtcWorkerProtocol.BuildWorkerArguments(pipeName, 12345).Split(' ');
        Assert.IsTrue(SmtcWorkerProtocol.TryParseWorkerArguments(args, out var parsedPipe, out var parsedPid));
        Assert.AreEqual(pipeName, parsedPipe);
        Assert.AreEqual(12345, parsedPid);

        Assert.IsFalse(SmtcWorkerProtocol.TryParseWorkerArguments(["--smtc-worker", "--pipe", "evil", "--parent-pid", "12"], out _, out _));
        Assert.IsFalse(SmtcWorkerProtocol.TryParseWorkerArguments(["--smtc-worker", "--pipe", pipeName, "--parent-pid", "0"], out _, out _));
    }

    [TestMethod]
    public void RecoveryPolicyBacksOffTripsCircuitBreakerAndResetsAfterHealthyPeriod()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
        var policy = new SmtcWorkerRecoveryPolicy(clock);

        var d1 = policy.RecordUnexpectedExit();
        var d2 = policy.RecordUnexpectedExit();
        var d3 = policy.RecordUnexpectedExit();
        var d4 = policy.RecordUnexpectedExit();
        var d5 = policy.RecordUnexpectedExit();

        Assert.IsTrue(d1.ShouldRestart && d1.Delay == TimeSpan.FromMilliseconds(200));
        Assert.IsTrue(d2.ShouldRestart && d2.Delay == TimeSpan.FromSeconds(1));
        Assert.IsTrue(d3.ShouldRestart && d3.Delay == TimeSpan.FromSeconds(3));
        Assert.IsTrue(d4.ShouldRestart && d4.Delay == TimeSpan.FromSeconds(10));
        Assert.IsFalse(d5.ShouldRestart);
        Assert.IsTrue(d5.CircuitOpened);
        Assert.IsTrue(policy.IsCircuitOpen);

        policy.Reset();
        policy.MarkHealthy();
        clock.Advance(TimeSpan.FromSeconds(31));
        var afterHealthy = policy.RecordUnexpectedExit();
        Assert.IsTrue(afterHealthy.ShouldRestart);
        Assert.AreEqual(TimeSpan.FromMilliseconds(200), afterHealthy.Delay);
    }

    [TestMethod]
    public async Task OutOfProcessBackendHandlesUnexpectedDisconnectAndAutoRecovers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
        var spawnCount = 0;
        var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionsDirtyRaised = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        InMemoryWorkerSession? currentWorker = null;
        var backend = new OutOfProcessSmtcBackend(
            async ct =>
            {
                var index = Interlocked.Increment(ref spawnCount);
                var session = await InMemoryWorkerSession.CreateAsync(index, ct);
                currentWorker = (InMemoryWorkerSession)session;
                if (index == 2)
                    reconnected.TrySetResult(true);
                return session;
            },
            timeProvider: clock);

        backend.Changed += ev =>
        {
            if (ev.Kind == SmtcBackendEventKind.SessionsDirty)
                sessionsDirtyRaised.TrySetResult(true);
        };

        await backend.StartAsync(default);
        Assert.AreEqual(1, spawnCount);
        var sessions = await backend.GetSessionsAsync(default);
        Assert.IsNotNull(sessions);
        Assert.AreEqual("worker-1", sessions[0].Id);

        // 模拟子进程在运行期突然崩掉（断管）。
        currentWorker!.Crash();

        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await sessionsDirtyRaised.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var recoveredSessions = await backend.GetSessionsAsync(default);
        Assert.IsNotNull(recoveredSessions);
        Assert.AreEqual("worker-2", recoveredSessions[0].Id);

        await backend.StopAsync();
        await backend.StopAsync();
        backend.Dispose();
    }

    [TestMethod]
    public void ChildProcessJobExtendedLimitStructHasExpectedX64Size()
    {
        if (IntPtr.Size == 8)
            Assert.AreEqual(144, Marshal.SizeOf<ChildProcessJob.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    [TestMethod]
    [TestCategory("Native")]
    public void ChildProcessJobCreatesAndDisposesIdempotently()
    {
        var job = new ChildProcessJob();
        Assert.IsTrue(job.IsValid);
        job.Dispose();
        Assert.IsFalse(job.IsValid);
        job.Dispose();
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class InMemoryWorkerSession : ISmtcWorkerSession
    {
        private readonly AnonymousPipeServerStream _parentRead;
        private readonly AnonymousPipeClientStream _workerWrite;
        private readonly AnonymousPipeServerStream _parentWrite;
        private readonly AnonymousPipeClientStream _workerRead;
        private readonly DuplexStream _parentStream;
        private readonly DuplexStream _workerStream;
        private readonly CancellationTokenSource _cts = new();
        private readonly int _index;
        private int _crashed;
        private int _disposed;

        private InMemoryWorkerSession(int index)
        {
            _index = index;
            _parentRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            _workerWrite = new AnonymousPipeClientStream(PipeDirection.Out, _parentRead.GetClientHandleAsString());
            _parentWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            _workerRead = new AnonymousPipeClientStream(PipeDirection.In, _parentWrite.GetClientHandleAsString());
            _parentStream = new DuplexStream(_parentRead, _parentWrite);
            _workerStream = new DuplexStream(_workerRead, _workerWrite);
            _ = Task.Run(ServeAsync);
        }

        public static Task<ISmtcWorkerSession> CreateAsync(int index, CancellationToken _) =>
            Task.FromResult<ISmtcWorkerSession>(new InMemoryWorkerSession(index));

        public Stream Stream => _parentStream;
        public int? TryGetExitCode() => Volatile.Read(ref _crashed) != 0 ? unchecked((int)0xC0000374) : null;
        public Task GracefulStopAsync(CancellationToken _) => Task.CompletedTask;

        public void Crash()
        {
            Interlocked.Exchange(ref _crashed, 1);
            _cts.Cancel();
            try { _workerWrite.Dispose(); } catch (Exception) { }
            try { _workerRead.Dispose(); } catch (Exception) { }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var frame = await SmtcWorkerProtocol.ReadFrameAsync(_workerStream, _cts.Token).ConfigureAwait(false);
                    if (frame is null)
                        break;
                    var request = SmtcWorkerProtocol.DecodeRequest(frame);
                    var response = request.Operation switch
                    {
                        SmtcWorkerOperation.Start => new SmtcWorkerResponse(true),
                        SmtcWorkerOperation.Stop => new SmtcWorkerResponse(true),
                        SmtcWorkerOperation.GetSessions => new SmtcWorkerResponse(true, Sessions: [new($"worker-{_index}", $"app-{_index}")]),
                        SmtcWorkerOperation.GetOsSessionCount => new SmtcWorkerResponse(true, OsSessionCount: 1),
                        SmtcWorkerOperation.GetFocusedSessionId => new SmtcWorkerResponse(true, FocusedSessionId: $"worker-{_index}"),
                        _ => new SmtcWorkerResponse(true)
                    };
                    await SmtcWorkerProtocol.WriteFrameAsync(_workerStream, SmtcWorkerProtocol.EncodeResponse(frame.RequestId, response), _cts.Token).ConfigureAwait(false);
                    if (request.Operation == SmtcWorkerOperation.Stop)
                        break;
                }
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _cts.Cancel();
            try { _parentWrite.Dispose(); } catch (Exception) { }
            try { _parentRead.Dispose(); } catch (Exception) { }
            try { _workerWrite.Dispose(); } catch (Exception) { }
            try { _workerRead.Dispose(); } catch (Exception) { }
            _cts.Dispose();
        }
    }

    private sealed class DuplexStream(Stream readStream, Stream writeStream) : Stream
    {
        public override bool CanRead => readStream.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => writeStream.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writeStream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => writeStream.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => readStream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => readStream.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writeStream.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => writeStream.WriteAsync(buffer, cancellationToken);
    }
}
