// 后台轮询独占读取器；歌曲信息取自实时窗口标题，不读取滞后的播放历史或加密数据库。
using System.Globalization;
using AFMediaBar.Classes.Models;

namespace AFMediaBar.Classes.Services.Media.Sources.KuGou;

internal sealed record KuGouPlaybackInfo(string Title, string Artist, double Position, double Duration, bool IsPlaying,
    bool UsesSessionMetadata = false)
{
    // 曲目的原始内存时长可用于区分同名、同歌手的不同版本。
    internal string Identity => string.Join('\u001f', Title.Trim().ToUpperInvariant(), Artist.Trim().ToUpperInvariant(),
        Duration.ToString("R", CultureInfo.InvariantCulture));
}

internal interface IKuGouPlaybackReader : IDisposable
{
    KuGouPlaybackInfo? Read(MediaSnapshot session);
}

internal sealed class KuGouPlaybackReader : IKuGouPlaybackReader
{
    private static readonly KuGouSourcePolicy _sourcePolicy = new();
    private readonly KuGouModuleTimelineReader _moduleTimelineReader = new();
    private KuGou? _player;
    private bool _disposed;

    public KuGouPlaybackInfo? Read(MediaSnapshot session)
    {
        if (_disposed)
            return null;

        var isMatchingSmtc = session.IsConnected && _sourcePolicy.Matches(session.SourceId);
        try
        {
            if (_player is null && !_moduleTimelineReader.HasActiveTarget)
                _player = KuGou.Attach();

            // 已登记构建完全沿用既有独立读取与 SMTC 时间轴增强行为。
            if (_player is { IsVerifiedBuild: true })
            {
                if (_player.TryReadPlayback(out var info))
                    return info;
                if (isMatchingSmtc &&
                    _player.TryReadTimeline(out var position, out var duration) &&
                    duration > 0 && duration <= 86_400 && position <= duration + 2)
                {
                    return new(session.Title, session.Artist, position, duration, session.IsPlaying, true);
                }

                ResetPlayer();
                return null;
            }

            // KuGouBuildProfiles 未命中时，优先使用单个 kugou.dll 的 x64 特征码时间轴作为 SMTC 兜底。
            if (isMatchingSmtc)
            {
                if (_moduleTimelineReader.Read(session.Title, session.Artist) is { } sample)
                {
                    ResetPlayer();
                    return new(
                        session.Title,
                        session.Artist,
                        sample.Position.TotalSeconds,
                        sample.Duration.TotalSeconds,
                        session.IsPlaying,
                        true);
                }

                if (_player is not null &&
                    _player.TryReadTimeline(out var position, out var duration) &&
                    duration > 0 && duration <= 86_400 && position <= duration + 2)
                {
                    return new(session.Title, session.Artist, position, duration, session.IsPlaying, true);
                }
            }
            else
            {
                _moduleTimelineReader.Reset();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 进程退出或窗口重建时重新附加，不保留上一首歌曲。
            _moduleTimelineReader.Reset();
        }

        ResetPlayer();
        return null;
    }

    private void ResetPlayer()
    {
        _player?.Dispose();
        _player = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ResetPlayer();
        _moduleTimelineReader.Dispose();
    }
}

internal static class KuGouTrackMetadata
{
    internal static bool TryParse(string? caption, out string title, out string artist)
    {
        title = artist = string.Empty;
        const string suffix = " - 酷狗音乐";
        var text = caption?.Trim();
        if (text is null || !text.EndsWith(suffix, StringComparison.Ordinal)) return false;
        text = text[..^suffix.Length].Trim();
        if (text.Length == 0) return false;
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0)
        {
            artist = text[..separator].Trim().Replace('、', ',');
            title = text[(separator + 3)..].Trim();
        }
        else title = text;
        return title.Length > 0;
    }
}
