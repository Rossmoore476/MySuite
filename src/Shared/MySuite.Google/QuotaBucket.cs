namespace MySuite.Google;

/// <summary>
/// Limits one account's API use. It counts the units spent in the last 60 seconds, so no
/// one-minute stretch ever goes over the limit, yet a burst can use the whole minute's worth.
/// </summary>
public sealed class QuotaBucket(int unitsPerMinute = QuotaBucket.DefaultUnitsPerMinute, TimeProvider? time = null)
{
    /// <summary>80% of Gmail's 6,000 units per user per minute.</summary>
    public const int DefaultUnitsPerMinute = 4800;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly long _start = (time ?? TimeProvider.System).GetTimestamp();
    private readonly SemaphoreSlim _turn = new(1);
    private readonly Lock _lock = new();
    private readonly Queue<(TimeSpan At, int Units)> _spent = new();
    private int _total;
    private TimeSpan _pausedUntil;

    /// <summary>Waits, first come first served, until the units fit, then spends them.</summary>
    public async Task TakeAsync(int units, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(units, unitsPerMinute);
        await _turn.WaitAsync(ct);
        try
        {
            while (WaitFor(units) is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Holds back every request for a while, after Google said there were too many.</summary>
    public void PauseFor(TimeSpan duration)
    {
        lock (_lock)
        {
            var until = Now + duration;
            if (until > _pausedUntil) _pausedUntil = until;
        }
    }

    private TimeSpan Now => _time.GetElapsedTime(_start);

    // Spends the units and returns zero, or returns how long to wait before asking again.
    private TimeSpan WaitFor(int units)
    {
        lock (_lock)
        {
            var now = Now;
            if (_pausedUntil > now) return RoundUp(_pausedUntil - now);
            while (_spent.TryPeek(out var oldest) && now - oldest.At >= Window) _total -= _spent.Dequeue().Units;
            if (_total + units > unitsPerMinute) return RoundUp(Window - (now - _spent.Peek().At));
            _spent.Enqueue((now, units));
            _total += units;
            return TimeSpan.Zero;
        }
    }

    // Timers count whole milliseconds; rounding down would wake up early and spin.
    private static TimeSpan RoundUp(TimeSpan wait) => TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
}
