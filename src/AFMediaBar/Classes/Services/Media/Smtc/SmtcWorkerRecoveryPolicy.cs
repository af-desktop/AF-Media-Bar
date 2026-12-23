// SMTC 子进程崩溃恢复退避与滑动窗口熔断策略；纯逻辑，可注入 TimeProvider 测试。
namespace AFMediaBar.Classes.Services.Media.Smtc;

internal readonly record struct SmtcWorkerRecoveryDecision(bool ShouldRestart, TimeSpan Delay, int FailuresInWindow, bool CircuitOpened);

/// <summary>控制 SMTC 子进程意外退出后的重建间隔，避免异常环境下无限拉起空转。</summary>
internal sealed class SmtcWorkerRecoveryPolicy
{
    private static readonly TimeSpan[] _backoffSchedule =
    [
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(10)
    ];

    internal static readonly TimeSpan FailureWindow = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan HealthyResetDuration = TimeSpan.FromSeconds(30);
    internal const int MaximumFailuresInWindow = 5;

    private readonly TimeProvider _timeProvider;
    private readonly Queue<DateTimeOffset> _failures = new();
    private int _consecutiveFailures;
    private bool _circuitOpen;
    private DateTimeOffset? _healthySinceUtc;

    internal SmtcWorkerRecoveryPolicy(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal bool IsCircuitOpen => _circuitOpen;

    internal void MarkHealthy()
    {
        var now = _timeProvider.GetUtcNow();
        if (_healthySinceUtc is null)
            _healthySinceUtc = now;
    }

    internal void Reset()
    {
        _failures.Clear();
        _consecutiveFailures = 0;
        _circuitOpen = false;
        _healthySinceUtc = null;
    }

    internal SmtcWorkerRecoveryDecision RecordUnexpectedExit()
    {
        var now = _timeProvider.GetUtcNow();
        if (_healthySinceUtc is { } healthySince && now - healthySince >= HealthyResetDuration)
        {
            _consecutiveFailures = 0;
        }
        _healthySinceUtc = null;

        while (_failures.Count > 0 && now - _failures.Peek() > FailureWindow)
            _failures.Dequeue();

        _failures.Enqueue(now);
        _consecutiveFailures++;

        if (_failures.Count >= MaximumFailuresInWindow)
        {
            _circuitOpen = true;
            return new SmtcWorkerRecoveryDecision(false, TimeSpan.Zero, _failures.Count, true);
        }

        var delayIndex = Math.Min(_consecutiveFailures - 1, _backoffSchedule.Length - 1);
        return new SmtcWorkerRecoveryDecision(true, _backoffSchedule[delayIndex], _failures.Count, false);
    }
}
