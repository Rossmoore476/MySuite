using MySuite.Core;

namespace MySuite.Sync.Tests;

public sealed class SyncSchedulerTests : IAsyncDisposable
{
    private static readonly PollIntervals Intervals = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private readonly FakeTasks _tasks = new();
    private readonly ManualConnectivity _network = new();
    private readonly Worker _worker = new();
    private readonly SyncScheduler _scheduler;
    private SyncStatus? _status;

    public SyncSchedulerTests()
    {
        _scheduler = new(_worker, _tasks.Runner, Intervals, _network, _tasks.Time);
        _scheduler.StatusChanged += (_, status) => _status = status;
    }

    [Theory]
    [InlineData(WindowActivity.Focused, 30)]
    [InlineData(WindowActivity.Open, 120)]
    [InlineData(WindowActivity.TrayOnly, 300)]
    public async Task Polls_at_once_and_then_as_often_as_the_window_state_asks(WindowActivity activity, int seconds)
    {
        _scheduler.Activity = activity;
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        await AdvanceAsync(seconds - 1);
        Assert.Equal(1, _worker.Polls);
        await AdvanceAsync(1);
        await PolledAsync(2);
    }

    [Fact]
    public async Task Focusing_a_window_shortens_the_current_wait()
    {
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        await AdvanceAsync(40);
        Assert.Equal(1, _worker.Polls);
        _scheduler.Activity = WindowActivity.Focused;
        await PolledAsync(2);
    }

    [Fact]
    public async Task Queued_change_is_sent_without_waiting_for_the_next_poll()
    {
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        _tasks.Create("a");
        await UntilAsync(() => _tasks.Outbox.List(_tasks.Account).Count == 0);
        Assert.Equal(1, _worker.Polls);
    }

    [Fact]
    public async Task Failed_send_is_retried_on_its_own_schedule()
    {
        _tasks.Before = _ => new SendOutcome.Retry("503");
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        _tasks.Create("a");
        await UntilAsync(() => _tasks.Outbox.List(_tasks.Account)[0] is { Attempts: 1, State: Storage.OutboxState.Pending });
        _tasks.Before = _ => null;
        await SettleAsync();
        await AdvanceAsync(2);
        await UntilAsync(() => _tasks.Outbox.List(_tasks.Account).Count == 0);
    }

    [Fact]
    public async Task Nothing_runs_offline_and_everything_resumes_when_the_network_returns()
    {
        _network.IsOnline = false;
        _scheduler.Start(_tasks.Account);
        _tasks.Create("a");
        await UntilAsync(() => _status == SyncStatus.Offline);
        await AdvanceAsync(3600);
        Assert.Equal(0, _worker.Polls);
        Assert.Empty(_tasks.Sent);

        _network.IsOnline = true;
        await PolledAsync(1);
        Assert.Single(_tasks.Server);
    }

    [Fact]
    public async Task Failing_poll_backs_off_and_recovers()
    {
        _worker.Error = new HttpRequestException();
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        await UntilAsync(() => _status == SyncStatus.Failing);
        await AdvanceAsync(2);
        await PolledAsync(2);
        await AdvanceAsync(3);
        Assert.Equal(2, _worker.Polls);
        _worker.Error = null;
        await AdvanceAsync(1);
        await PolledAsync(3);
        await UntilAsync(() => _status == SyncStatus.Idle);
    }

    [Fact]
    public async Task Refused_sign_in_stops_only_that_account_until_it_is_started_again()
    {
        _worker.Error = new SignInRequiredException(_tasks.Account);
        _scheduler.Start(_tasks.Account);
        await UntilAsync(() => _status == SyncStatus.SignInAgain);
        await AdvanceAsync(3600);
        Assert.Equal(1, _worker.Polls);

        _worker.Error = null;
        _scheduler.Start(_tasks.Account);
        await PolledAsync(2);
        await UntilAsync(() => _status == SyncStatus.Idle);
    }

    [Fact]
    public async Task Sync_now_polls_at_once_and_stopping_ends_it()
    {
        _scheduler.Start(_tasks.Account);
        await PolledAsync(1);
        _scheduler.SyncNow(_tasks.Account);
        await PolledAsync(2);

        await _scheduler.StopAsync(_tasks.Account);
        _scheduler.SyncNow(_tasks.Account);
        await AdvanceAsync(3600);
        Assert.Equal(2, _worker.Polls);
    }

    private async Task PolledAsync(int times)
    {
        await UntilAsync(() => _worker.Polls >= times);
        Assert.Equal(times, _worker.Polls);
        await SettleAsync();
    }

    private async Task AdvanceAsync(int seconds)
    {
        _tasks.Time.Advance(TimeSpan.FromSeconds(seconds));
        await SettleAsync();
    }

    // Lets the background loop get back to waiting before the fake clock moves again.
    private static Task SettleAsync() => Task.Delay(100, TestContext.Current.CancellationToken);

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, limit.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _scheduler.DisposeAsync();
        _tasks.Dispose();
    }

    private sealed class Worker : ISyncWorker
    {
        private int _polls;

        public int Polls => Volatile.Read(ref _polls);
        public Exception? Error { get; set; }

        public Task PollAsync(AccountId account, CancellationToken ct)
        {
            Interlocked.Increment(ref _polls);
            return Error is null ? Task.CompletedTask : Task.FromException(Error);
        }
    }
}
