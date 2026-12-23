// 托盘滚轮双源（Raw Input 与悬停低级兜底）1:1 跨源去重；纯策略，由调用方持锁保护。
namespace AFMediaBar.Classes.Services;

internal enum TrayWheelSource
{
    RawInput,
    HoverHook
}

/// <summary>在短时间窗口内对不同捕获通道到达的同一滚轮格进行对称 1:1 抵消，不吞掉同源高速连滚。</summary>
internal sealed class TrayWheelDeduplicator
{
    private const int Capacity = 16;
    private const int WindowMilliseconds = 50;
    private readonly List<Entry> _entries = [];

    internal bool Accept(TrayWheelSource source, short delta, uint time)
    {
        if (delta == 0)
            return false;

        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var elapsed = unchecked((int)(time - _entries[i].Time));
            if (elapsed > WindowMilliseconds || elapsed < -WindowMilliseconds)
                _entries.RemoveAt(i);
        }

        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Source != source && _entries[i].Delta == delta)
            {
                _entries.RemoveAt(i);
                return false;
            }
        }

        if (_entries.Count >= Capacity)
            _entries.RemoveAt(0);
        _entries.Add(new(source, delta, time));
        return true;
    }

    internal void Clear() => _entries.Clear();

    private readonly record struct Entry(TrayWheelSource Source, short Delta, uint Time);
}
