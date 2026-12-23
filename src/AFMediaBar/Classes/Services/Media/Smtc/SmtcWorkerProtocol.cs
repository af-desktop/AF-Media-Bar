// SMTC 父子进程 IPC 协议：长度前缀帧 + UTF-8 JSON 头 + 可选原始封面字节；不引用 Windows.Media.Control。
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using Windows.Media;

namespace AFMediaBar.Classes.Services.Media.Smtc;

internal enum SmtcWorkerFrameKind : byte
{
    Request = 1,
    Response = 2,
    Event = 3
}

internal enum SmtcWorkerOperation
{
    Start = 1,
    Stop = 2,
    GetSessions = 3,
    Read = 4,
    Execute = 5,
    GetOsSessionCount = 6,
    GetFocusedSessionId = 7,
    ReleaseSession = 8
}

internal sealed record SmtcWorkerRequest(
    SmtcWorkerOperation Operation,
    string? SessionId = null,
    int Scope = 0,
    int Command = 0,
    double? PositionSeconds = null);

internal sealed record SmtcWorkerPlaybackDto(
    bool IsKnown,
    bool IsPlaying,
    bool CanTogglePlayPause,
    bool CanSkipPrevious,
    bool CanSkipNext,
    bool CanSeek,
    bool CanRepeat,
    int RepeatMode,
    double PlaybackRate,
    bool IsClosed,
    bool IsVideo,
    bool IsRepeatKnown)
{
    public static SmtcWorkerPlaybackDto FromModel(SmtcBackendPlayback model) => new(
        model.IsKnown, model.IsPlaying, model.CanTogglePlayPause, model.CanSkipPrevious,
        model.CanSkipNext, model.CanSeek, model.CanRepeat, (int)model.RepeatMode,
        model.PlaybackRate, model.IsClosed, model.IsVideo, model.IsRepeatKnown);

    public SmtcBackendPlayback ToModel() => new(
        IsKnown, IsPlaying, CanTogglePlayPause, CanSkipPrevious,
        CanSkipNext, CanSeek, CanRepeat,
        Enum.IsDefined(typeof(MediaPlaybackAutoRepeatMode), RepeatMode)
            ? (MediaPlaybackAutoRepeatMode)RepeatMode
            : MediaPlaybackAutoRepeatMode.None,
        PlaybackRate, IsClosed, IsVideo, IsRepeatKnown);
}

internal sealed record SmtcWorkerMediaDto(string Title, string Artist, string Album, bool IsVideo)
{
    public static SmtcWorkerMediaDto FromModel(SmtcBackendMedia model) =>
        new(model.Title, model.Artist, model.Album, model.IsVideo);

    public SmtcBackendMedia ToModel() => new(Title ?? string.Empty, Artist ?? string.Empty, Album ?? string.Empty, IsVideo);
}

internal sealed record SmtcWorkerTimelineDto(long StartTicks, long EndTicks, long PositionTicks, long LastUpdatedUtcTicks)
{
    public static SmtcWorkerTimelineDto FromModel(SmtcBackendTimeline model) => new(
        model.Start.Ticks, model.End.Ticks, model.Position.Ticks, model.LastUpdated.UtcTicks);

    public SmtcBackendTimeline ToModel() => new(
        TimeSpan.FromTicks(StartTicks),
        TimeSpan.FromTicks(EndTicks),
        TimeSpan.FromTicks(PositionTicks),
        LastUpdatedUtcTicks <= DateTimeOffset.MinValue.UtcTicks
            ? DateTimeOffset.MinValue
            : new DateTimeOffset(Math.Clamp(LastUpdatedUtcTicks, DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero));
}

internal sealed record SmtcWorkerReadDto(
    SmtcWorkerMediaDto Media,
    SmtcWorkerPlaybackDto Playback,
    SmtcWorkerTimelineDto Timeline,
    bool HasArtwork)
{
    public static SmtcWorkerReadDto FromModel(SmtcBackendRead model) => new(
        SmtcWorkerMediaDto.FromModel(model.Media),
        SmtcWorkerPlaybackDto.FromModel(model.Playback),
        SmtcWorkerTimelineDto.FromModel(model.Timeline),
        model.Artwork is { Length: > 0 });

    public SmtcBackendRead ToModel(byte[]? artwork) => new(
        Media.ToModel(), Playback.ToModel(), Timeline.ToModel(), artwork);
}

internal sealed record SmtcWorkerResponse(
    bool Success,
    string? Error = null,
    SmtcBackendSession[]? Sessions = null,
    SmtcWorkerReadDto? Read = null,
    bool CommandResult = false,
    int OsSessionCount = -1,
    string? FocusedSessionId = null);

internal sealed record SmtcWorkerFrame(
    SmtcWorkerFrameKind Kind,
    int RequestId,
    byte[] HeaderUtf8,
    byte[]? BinaryPayload = null);

/// <summary>有界长度前缀帧读写器，封面字节走原始二进制附加段避免 Base64 膨胀。</summary>
internal static class SmtcWorkerProtocol
{
    internal const string WorkerArgument = "--smtc-worker";
    internal const string PipeArgument = "--pipe";
    internal const string ParentPidArgument = "--parent-pid";
    internal const string PipeNamePrefix = "AFMediaBar.Smtc.";
    internal const int MaximumArtworkBytes = 4 * 1024 * 1024;
    internal const int MaximumHeaderBytes = 256 * 1024;
    internal const int MaximumFrameBytes = 1 + 4 + 4 + MaximumHeaderBytes + MaximumArtworkBytes;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    internal static SmtcWorkerFrame EncodeRequest(int requestId, SmtcWorkerRequest request) =>
        new(SmtcWorkerFrameKind.Request, requestId, JsonSerializer.SerializeToUtf8Bytes(request, _jsonOptions));

    internal static SmtcWorkerRequest DecodeRequest(SmtcWorkerFrame frame) =>
        JsonSerializer.Deserialize<SmtcWorkerRequest>(frame.HeaderUtf8, _jsonOptions)
        ?? throw new InvalidDataException("Invalid SMTC worker request frame.");

    internal static SmtcWorkerFrame EncodeResponse(int requestId, SmtcWorkerResponse response, byte[]? artwork = null)
    {
        if (artwork is { Length: > MaximumArtworkBytes })
            throw new InvalidDataException("Artwork payload exceeds maximum allowed size.");
        return new SmtcWorkerFrame(
            SmtcWorkerFrameKind.Response,
            requestId,
            JsonSerializer.SerializeToUtf8Bytes(response, _jsonOptions),
            artwork is { Length: > 0 } ? artwork : null);
    }

    internal static SmtcWorkerResponse DecodeResponse(SmtcWorkerFrame frame) =>
        JsonSerializer.Deserialize<SmtcWorkerResponse>(frame.HeaderUtf8, _jsonOptions)
        ?? throw new InvalidDataException("Invalid SMTC worker response frame.");

    internal static SmtcWorkerFrame EncodeEvent(SmtcBackendEvent value) =>
        new(SmtcWorkerFrameKind.Event, 0, JsonSerializer.SerializeToUtf8Bytes(value, _jsonOptions));

    internal static SmtcBackendEvent DecodeEvent(SmtcWorkerFrame frame) =>
        JsonSerializer.Deserialize<SmtcBackendEvent>(frame.HeaderUtf8, _jsonOptions)
        ?? throw new InvalidDataException("Invalid SMTC worker event frame.");

    internal static async Task WriteFrameAsync(Stream stream, SmtcWorkerFrame frame, CancellationToken cancellationToken)
    {
        var headerLength = frame.HeaderUtf8.Length;
        var payloadLength = frame.BinaryPayload?.Length ?? 0;
        if (headerLength > MaximumHeaderBytes)
            throw new InvalidDataException("Frame header exceeds maximum allowed size.");
        if (payloadLength > MaximumArtworkBytes)
            throw new InvalidDataException("Frame payload exceeds maximum allowed size.");

        var bodyLength = 1 + 4 + 4 + headerLength + payloadLength;
        if (bodyLength > MaximumFrameBytes)
            throw new InvalidDataException("Frame exceeds maximum allowed size.");

        var prefix = new byte[4 + 1 + 4 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(0, 4), bodyLength);
        prefix[4] = (byte)frame.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(5, 4), frame.RequestId);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(9, 4), headerLength);

        await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        if (headerLength > 0)
            await stream.WriteAsync(frame.HeaderUtf8, cancellationToken).ConfigureAwait(false);
        if (payloadLength > 0)
            await stream.WriteAsync(frame.BinaryPayload!, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SmtcWorkerFrame?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lengthBytes = new byte[4];
        if (!await ReadExactAsync(stream, lengthBytes, allowEofAtStart: true, cancellationToken).ConfigureAwait(false))
            return null;

        var bodyLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (bodyLength < 9 || bodyLength > MaximumFrameBytes)
            throw new InvalidDataException($"Invalid SMTC worker frame length: {bodyLength}.");

        var meta = new byte[9];
        if (!await ReadExactAsync(stream, meta, allowEofAtStart: false, cancellationToken).ConfigureAwait(false))
            throw new EndOfStreamException("Unexpected EOF while reading SMTC worker frame metadata.");

        var kind = (SmtcWorkerFrameKind)meta[0];
        if (kind is not (SmtcWorkerFrameKind.Request or SmtcWorkerFrameKind.Response or SmtcWorkerFrameKind.Event))
            throw new InvalidDataException($"Unknown SMTC worker frame kind: {meta[0]}.");

        var requestId = BinaryPrimitives.ReadInt32LittleEndian(meta.AsSpan(1, 4));
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(meta.AsSpan(5, 4));
        if (headerLength < 0 || headerLength > MaximumHeaderBytes || headerLength > bodyLength - 9)
            throw new InvalidDataException($"Invalid SMTC worker frame header length: {headerLength}.");

        var payloadLength = bodyLength - 9 - headerLength;
        if (payloadLength > MaximumArtworkBytes)
            throw new InvalidDataException($"Invalid SMTC worker frame payload length: {payloadLength}.");

        var header = headerLength > 0 ? new byte[headerLength] : [];
        if (headerLength > 0 && !await ReadExactAsync(stream, header, allowEofAtStart: false, cancellationToken).ConfigureAwait(false))
            throw new EndOfStreamException("Unexpected EOF while reading SMTC worker frame header.");

        byte[]? payload = null;
        if (payloadLength > 0)
        {
            payload = new byte[payloadLength];
            if (!await ReadExactAsync(stream, payload, allowEofAtStart: false, cancellationToken).ConfigureAwait(false))
                throw new EndOfStreamException("Unexpected EOF while reading SMTC worker frame payload.");
        }

        return new SmtcWorkerFrame(kind, requestId, header, payload);
    }

    internal static bool TryParseWorkerArguments(string[] args, out string pipeName, out int parentPid)
    {
        pipeName = string.Empty;
        parentPid = 0;
        if (args.Length == 0 || !args.Any(arg => string.Equals(arg, WorkerArgument, StringComparison.Ordinal)))
            return false;

        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], PipeArgument, StringComparison.Ordinal) && i + 1 < args.Length)
                pipeName = args[++i];
            else if (string.Equals(args[i], ParentPidArgument, StringComparison.Ordinal) && i + 1 < args.Length)
                _ = int.TryParse(args[++i], out parentPid);
        }

        return IsValidPipeName(pipeName) && parentPid > 0;
    }

    internal static bool IsValidPipeName(string? pipeName) =>
        !string.IsNullOrWhiteSpace(pipeName) &&
        pipeName.StartsWith(PipeNamePrefix, StringComparison.Ordinal) &&
        pipeName.Length > PipeNamePrefix.Length &&
        pipeName.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');

    internal static string CreatePipeName() => $"{PipeNamePrefix}{Environment.ProcessId}.{Guid.NewGuid():N}";

    internal static string BuildWorkerArguments(string pipeName, int parentPid) =>
        $"{WorkerArgument} {PipeArgument} {pipeName} {ParentPidArgument} {parentPid}";

    private static async Task<bool> ReadExactAsync(
        Stream stream,
        byte[] buffer,
        bool allowEofAtStart,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0 && allowEofAtStart)
                    return false;
                throw new EndOfStreamException("SMTC worker pipe closed mid-frame.");
            }
            offset += read;
        }
        return true;
    }
}
