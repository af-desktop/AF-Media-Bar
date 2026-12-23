// 基于单个 kugou.dll x64 特征码的酷狗时间轴按需只读读取器；仅申请 PROCESS_VM_READ，每次读取后立即释放句柄。
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AFMediaBar.Classes.Services.Media.Sources.Shared;
using Microsoft.Win32.SafeHandles;

namespace AFMediaBar.Classes.Services.Media.Sources.KuGou;

/// <summary>单次内存采样得到的实时位置、总时长与可选 MixSongID。</summary>
internal readonly record struct KuGouTimelineSample(TimeSpan Position, TimeSpan Duration, uint? MixSongId)
{
    internal const int MaximumDurationSeconds = 86_400;
}

/// <summary>
/// 未登记酷狗构建的 SMTC 时间轴兜底读取器：静态扫描磁盘上的 kugou.dll 并缓存布局，
/// 运行时按需只读校验双虚表与 SMTC 曲目身份，重读身份字段防切歌撕裂。
/// </summary>
internal sealed class KuGouModuleTimelineReader(TimeProvider? clock = null) : IDisposable
{
    private const uint ProcessVmRead = 0x0010;
    private const string PlayerModuleName = "kugou.dll";
    private const string CaptionSuffix = " - 酷狗音乐";
    private const int MaximumModuleBytes = 64 * 1024 * 1024;
    private const int MaximumCaptionBytes = 2048;
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(1);
    private static readonly string[] ProcessNames = ["KuGou", "KuGouMusic"];
    private static readonly string[] AudioExtensions =
    [
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".wma", ".ape", ".opus",
        ".kgm", ".kgma", ".kgg", ".vpr"
    ];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly byte[] _slot = new byte[sizeof(long)];
    private readonly byte[] _player = new byte[KuGouModuleLayout.SongPointerOffset + sizeof(long)];
    private readonly byte[] _song = new byte[KuGouModuleLayout.MixSongIdOffset + sizeof(uint)];
    private readonly byte[] _verifiedSong = new byte[KuGouModuleLayout.MixSongIdOffset -
                                                     KuGouModuleLayout.CaptionPointerOffset + sizeof(uint)];
    private readonly byte[] _caption = new byte[MaximumCaptionBytes];
    private PlayerTarget? _target;
    private ModuleImage? _image;
    private long? _lastDiscovery;
    private bool _disposed;

    internal bool HasActiveTarget
    {
        get
        {
            lock (_gate)
                return !_disposed && _target is not null;
        }
    }

    internal KuGouTimelineSample? Read(string title, string artist, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !Environment.Is64BitProcess || string.IsNullOrWhiteSpace(title))
                return null;

            if (_target is { } target)
            {
                if (ReadSample(target, title, artist, out var processUnavailable) is { } current)
                    return current;
                if (processUnavailable)
                    _target = null;
            }

            var now = _clock.GetTimestamp();
            if (_lastDiscovery is { } previous && _clock.GetElapsedTime(previous, now) < DiscoveryInterval)
                return null;
            _lastDiscovery = now;
            return Discover(title, artist, cancellationToken);
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _target = null;
            _lastDiscovery = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _target = null;
            _image = null;
        }
    }

    private KuGouTimelineSample? Discover(string title, string artist, CancellationToken cancellationToken)
    {
        int sessionId;
        using (var currentProcess = Process.GetCurrentProcess())
            sessionId = currentProcess.SessionId;

        var processes = GetProcesses();
        PlayerTarget? matched = null;
        KuGouTimelineSample? sample = null;
        try
        {
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsInSession(process, sessionId))
                    continue;

                try
                {
                    var module = process.Modules.Cast<ProcessModule>().FirstOrDefault(candidate =>
                        candidate.ModuleName.Equals(PlayerModuleName, StringComparison.OrdinalIgnoreCase));
                    if (module is null || ReadLayout(module.FileName, cancellationToken) is not { } layout)
                        continue;

                    var target = new PlayerTarget(process.Id, module.BaseAddress.ToInt64(), layout);
                    if (ReadSample(target, title, artist, out _) is not { } candidate)
                        continue;
                    if (matched is not null)
                    {
                        MediaReadDiagnostics.Report("kugou", "signature-discover", "发现多个匹配酷狗进程，已拒绝", process.Id, process.ProcessName);
                        return null;
                    }
                    matched = target;
                    sample = candidate;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
                {
                }
            }

            if (matched is { } targetMatch)
                _target = targetMatch;
            return sample;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private KuGouModuleLayout? ReadLayout(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaximumModuleBytes)
            return null;
        if (_image is { } cached &&
            string.Equals(cached.Path, path, StringComparison.OrdinalIgnoreCase) &&
            cached.Length == info.Length &&
            cached.ModifiedUtc == info.LastWriteTimeUtc)
        {
            return cached.Layout;
        }

        var layout = KuGouModuleLayout.Resolve(File.ReadAllBytes(path), cancellationToken);
        _image = new ModuleImage(path, info.Length, info.LastWriteTimeUtc, layout);
        if (layout is { } found)
        {
            MediaReadDiagnostics.Info("kugou",
                $"单模块特征码已解析 mode=signature-fallback root=0x{found.RootRva.ToString("X", CultureInfo.InvariantCulture)} " +
                $"playerVt=0x{found.PlayerVtableRva.ToString("X", CultureInfo.InvariantCulture)} " +
                $"songVt=0x{found.SongVtableRva.ToString("X", CultureInfo.InvariantCulture)}");
        }
        else
        {
            MediaReadDiagnostics.Report("kugou", "signature-resolve", "kugou.dll 未命中唯一特征码或结构不匹配");
        }
        return layout;
    }

    private KuGouTimelineSample? ReadSample(PlayerTarget target, string title, string artist, out bool processUnavailable)
    {
        processUnavailable = false;
        using var process = OpenRead(target.ProcessId);
        if (process.IsInvalid)
        {
            processUnavailable = true;
            return null;
        }

        if (!TryRead(process, target.ModuleBase + target.Layout.RootRva, _slot))
        {
            processUnavailable = true;
            return null;
        }

        var playerAddress = ReadInt64(_slot, 0);
        if (!TryRead(process, playerAddress, _player) ||
            ReadInt64(_player, 0) != target.ModuleBase + target.Layout.PlayerVtableRva)
        {
            return null;
        }

        var songAddress = ReadInt64(_player, KuGouModuleLayout.SongPointerOffset);
        if (!TryRead(process, songAddress, _song) ||
            ReadInt64(_song, 0) != target.ModuleBase + target.Layout.SongVtableRva)
        {
            return null;
        }

        var captionAddress = ReadInt64(_song, KuGouModuleLayout.CaptionPointerOffset);
        var captionBytes = ReadAvailable(process, captionAddress, _caption);
        if (DecodeCaption(_caption.AsSpan(0, captionBytes)) is not { } caption ||
            !MatchesTrack(caption, title, artist))
        {
            return null;
        }

        // 跟随标题指针后重读身份字段（标题指针、总时长、MixSongID）防切歌撕裂；实时位置允许正常推进。
        if (!TryRead(process, songAddress + KuGouModuleLayout.CaptionPointerOffset, _verifiedSong) ||
            ReadInt64(_verifiedSong, 0) != captionAddress ||
            !MatchesField(KuGouModuleLayout.DurationOffset, sizeof(int)) ||
            !MatchesField(KuGouModuleLayout.MixSongIdOffset, sizeof(uint)))
        {
            return null;
        }

        return CreateSample(
            BinaryPrimitives.ReadInt32LittleEndian(_song.AsSpan(KuGouModuleLayout.DurationOffset)),
            ReadInt64(_song, KuGouModuleLayout.PositionOffset),
            BinaryPrimitives.ReadUInt32LittleEndian(_song.AsSpan(KuGouModuleLayout.MixSongIdOffset)));
    }

    private bool MatchesField(int offset, int length) =>
        _song.AsSpan(offset, length).SequenceEqual(
            _verifiedSong.AsSpan(offset - KuGouModuleLayout.CaptionPointerOffset, length));

    internal static string? DecodeCaption(ReadOnlySpan<byte> bytes)
    {
        for (var index = 0; index + 1 < bytes.Length; index += sizeof(char))
        {
            if (bytes[index] == 0 && bytes[index + 1] == 0)
            {
                if (index == 0)
                    return null;
                var decoded = Encoding.Unicode.GetString(bytes[..index]).Trim();
                return decoded.Length == 0 ? null : decoded;
            }
        }

        return null;
    }

    internal static bool MatchesTrack(string caption, string smtcTitle, string smtcArtist)
    {
        var normalizedCaption = NormalizeCaption(caption);
        var expectedTitle = smtcTitle.Trim();
        var expectedArtist = smtcArtist.Trim();
        if (normalizedCaption.Length == 0 || expectedTitle.Length == 0)
            return false;

        var search = 0;
        var hasSeparator = false;
        while (search < normalizedCaption.Length)
        {
            var separator = normalizedCaption.IndexOf(" - ", search, StringComparison.Ordinal);
            if (separator < 0)
                break;
            hasSeparator = true;
            var captionArtist = normalizedCaption[..separator].Trim();
            var captionTitle = normalizedCaption[(separator + 3)..].Trim();
            if (string.Equals(captionTitle, expectedTitle, StringComparison.OrdinalIgnoreCase) &&
                (expectedArtist.Length == 0 || ArtistsMatch(captionArtist, expectedArtist)))
            {
                return true;
            }

            search = separator + 3;
        }

        return !hasSeparator &&
               expectedArtist.Length == 0 &&
               string.Equals(normalizedCaption, expectedTitle, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeCaption(string caption)
    {
        var text = caption.Trim();
        if (text.EndsWith(CaptionSuffix, StringComparison.Ordinal))
            text = text[..^CaptionSuffix.Length].Trim();

        foreach (var extension in AudioExtensions)
        {
            if (text.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                text = text[..^extension.Length].Trim();
                break;
            }
        }

        return text;
    }

    private static bool ArtistsMatch(string captionArtist, string smtcArtist)
    {
        if (string.Equals(captionArtist, smtcArtist, StringComparison.OrdinalIgnoreCase))
            return true;

        var memoryArtists = captionArtist.Split([',', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var reportedArtists = smtcArtist.Split([',', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (memoryArtists.Length == 0 || reportedArtists.Length == 0)
            return false;

        return memoryArtists.SequenceEqual(reportedArtists, StringComparer.OrdinalIgnoreCase) ||
               (reportedArtists.Length == 1 && string.Equals(memoryArtists[0], reportedArtists[0], StringComparison.OrdinalIgnoreCase)) ||
               (memoryArtists.Length == 1 && string.Equals(reportedArtists[0], memoryArtists[0], StringComparison.OrdinalIgnoreCase));
    }

    internal static KuGouTimelineSample? CreateSample(int durationMilliseconds, long positionTicks, uint mixSongId)
    {
        if (durationMilliseconds <= 0 ||
            durationMilliseconds > KuGouTimelineSample.MaximumDurationSeconds * 1000L ||
            positionTicks < 0)
        {
            return null;
        }

        var duration = TimeSpan.FromMilliseconds(durationMilliseconds);
        if (positionTicks > duration.Ticks + 2 * TimeSpan.TicksPerSecond)
            return null;
        return new(
            TimeSpan.FromTicks(Math.Min(positionTicks, duration.Ticks)),
            duration,
            mixSongId == 0 ? null : mixSongId);
    }

    private static List<Process> GetProcesses()
    {
        var result = new List<Process>();
        foreach (var name in ProcessNames)
        {
            try
            {
                result.AddRange(Process.GetProcessesByName(name));
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        }
        return result;
    }

    private static bool IsInSession(Process process, int sessionId)
    {
        try
        {
            return !process.HasExited && process.SessionId == sessionId;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static long ReadInt64(ReadOnlySpan<byte> value, int offset) =>
        BinaryPrimitives.ReadInt64LittleEndian(value[offset..]);

    private static SafeProcessHandle OpenRead(int processId) => OpenProcess(ProcessVmRead, false, processId);

    private static bool TryRead(SafeProcessHandle process, long address, byte[] buffer) =>
        IsPointer(address) &&
        ReadProcessMemory(process, (nint)address, buffer, buffer.Length, out var read) &&
        read == buffer.Length;

    private static int ReadAvailable(SafeProcessHandle process, long address, byte[] buffer)
    {
        if (!IsPointer(address))
            return 0;
        _ = ReadProcessMemory(process, (nint)address, buffer, buffer.Length, out var read);
        return (int)Math.Clamp((long)read, 0, buffer.Length);
    }

    private static bool IsPointer(long address) => address is >= 0x10000 and < 0x800000000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        SafeProcessHandle process,
        nint baseAddress,
        [Out] byte[] buffer,
        nint size,
        out nint bytesRead);

    private readonly record struct PlayerTarget(int ProcessId, long ModuleBase, KuGouModuleLayout Layout);

    private sealed record ModuleImage(string Path, long Length, DateTime ModifiedUtc, KuGouModuleLayout? Layout);
}
