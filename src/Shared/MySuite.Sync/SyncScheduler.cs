using System.Collections.Concurrent;
using MySuite.Core;

namespace MySuite.Sync;

public enum WindowActivity
{
    TrayOnly,
    Open,
    Focused,
}

public sealed record PollIntervals(TimeSpan Focused, TimeSpan Open, TimeSpan TrayOnly)
{
    internal TimeSpan For(WindowActivity activity) => activity switch
    {
        WindowActivity.Focused => Focused,
        WindowActivity.Open => Open,
        _ => TrayOnly,
    };
}

public enum SyncStatus
{
    Idle,
    Syncing,
    Offline,

    /// <summary>The last sync failed; it will be tried again soon.</summary>
    Failing,

    /// <summary>Sync has stopped until <see cref="SyncScheduler.Start"/> is called after a new sign-in.</summary>
    SignInAgain,
}

public interface ISyncWorker
{
    /// <summary>Asks Google what changed for one account and stores it.</summary>
    Task PollAsync(AccountId account, CancellationToken ct);
}

/// <summary>Runs one background loop per account that sends queued changes and polls Google.</summary>
public sealed class SyncScheduler : IAsyncDisposable
{
    private readonly ISyncWorker _worker;
    private readonly OutboxRunner _runner;
    private readonly PollIntervals _intervals;
    private readonly IConnectivity _connectivity;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<AccountId, Loop> _loops = new();
    private WindowActivity _activity;

    public SyncScheduler(ISyncWorker worker, OutboxRunner runner, PollIntervals intervals, IConnectivity connectivity, TimeProvider? time = null)
    {
        (_worker, _runner, _intervals, _connectivity, _time) = (worker, runner, intervals, connectivity, time ?? TimeProvider.System);
        _connectivity.Changed += OnConnectivityChanged;
        _runner.Outbox.Queued += Wake;
    }

    /// <summary>Raised on a background thread when an account's status changes.</summary>
    public event Action<AccountId, SyncStatus>? StatusChanged;

    /// <summary>How visible the app is, which decides how often it polls.</summary>
    public WindowActivity Activity
    {
        get => _activity;
        set
        {
            _activity = value;
            foreach (var loop in _loops.Values) loop.Wake();
        }
    }

    /// <summary>Starts syncing an account, right away. Does nothing if it's already running.</summary>
    public void Start(AccountId account)
    {
        var added = new Loop();
        if (_loops.TryAdd(account, added)) added.Task = Task.Run(() => RunAsync(account, added));
    }

    /// <summary>Stops an account and waits until nothing of it is running, so its data can be removed.</summary>
    public async Task StopAsync(AccountId account)
    {
        if (!_loops.TryRemove(account, out var loop)) return;
        await loop.Stop.CancelAsync();
        await loop.Task;
    }

    public void SyncNow(AccountId account)
    {
        if (!_loops.TryGetValue(account, out var loop)) return;
        loop.Hurry = true;
        loop.Wake();
    }

    public async ValueTask DisposeAsync()
    {
        _connectivity.Changed -= OnConnectivityChanged;
        _runner.Outbox.Queued -= Wake;
        await Task.WhenAll(_loops.Keys.Select(StopAsync));
    }

    private void Wake(AccountId account)
    {
        if (_loops.TryGetValue(account, out var loop)) loop.Wake();
    }

    private void OnConnectivityChanged()
    {
        foreach (var loop in _loops.Values)
        {
            if (_connectivity.IsOnline) loop.Hurry = true;
            loop.Wake();
        }
    }

    private async Task RunAsync(AccountId account, Loop loop)
    {
        var ct = loop.Stop.Token;
        var start = _time.GetTimestamp();
        TimeSpan? lastPoll = null, retryAt = null;
        var failures = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!_connectivity.IsOnline)
                {
                    Report(SyncStatus.Offline);
                    await loop.WaitAsync(null, _time);
                    continue;
                }

                if (loop.Hurry)
                {
                    loop.Hurry = false;
                    (lastPoll, retryAt) = (null, null);
                    _runner.Outbox.RetryNow(account);
                }

                DateTimeOffset? outboxDue = null;
                try
                {
                    var pollDue = PollDue() <= Now();
                    if (pollDue || _runner.Outbox.Next(account).Entry is not null) Report(SyncStatus.Syncing);
                    outboxDue = await _runner.DrainAsync(account, ct);
                    if (pollDue)
                    {
                        await _worker.PollAsync(account, ct);
                        (lastPoll, retryAt, failures) = (Now(), null, 0);
                    }
                    Report(failures == 0 ? SyncStatus.Idle : SyncStatus.Failing);
                }
                catch (SignInRequiredException)
                {
                    _loops.TryRemove(new(account, loop));
                    Report(SyncStatus.SignInAgain);
                    return;
                }
                catch (OfflineException) when (!_connectivity.IsOnline)
                {
                    continue;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    retryAt = Now() + Backoff.After(++failures);
                    Report(SyncStatus.Failing);
                }

                var wait = PollDue() - Now();
                if (outboxDue - _time.GetUtcNow() is { } outboxWait && outboxWait < wait) wait = outboxWait;
                await loop.WaitAsync(wait, _time);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        TimeSpan Now() => _time.GetElapsedTime(start);

        TimeSpan PollDue() => retryAt ?? (lastPoll is { } last ? last + _intervals.For(_activity) : TimeSpan.Zero);

        void Report(SyncStatus status)
        {
            if (loop.Status == status) return;
            loop.Status = status;
            StatusChanged?.Invoke(account, status);
        }
    }

    private sealed class Loop
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public CancellationTokenSource Stop { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public SyncStatus? Status { get; set; }

        /// <summary>Poll and retry at the next turn, whatever the timers say.</summary>
        public volatile bool Hurry;

        public void Wake()
        {
            try { _signal.Release(); } catch (SemaphoreFullException) { /* Already going to wake. */ }
        }

        /// <summary>Waits for a wake-up or, at most, the given time.</summary>
        public async Task WaitAsync(TimeSpan? limit, TimeProvider time)
        {
            if (limit is null)
            {
                await _signal.WaitAsync(Stop.Token);
                return;
            }
            if (limit <= TimeSpan.Zero) return;
            using var timer = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Ceiling(limit.Value.TotalMilliseconds)), time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, Stop.Token);
            try
            {
                await _signal.WaitAsync(either.Token);
            }
            catch (OperationCanceledException) when (!Stop.IsCancellationRequested)
            {
            }
        }
    }
}
