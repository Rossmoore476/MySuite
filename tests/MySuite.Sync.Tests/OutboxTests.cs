using System.Text.Json.Nodes;
using MySuite.Core;
using MySuite.Storage;

namespace MySuite.Sync.Tests;

public sealed class OutboxTests : IDisposable
{
    private readonly FakeTasks _tasks = new();

    [Fact]
    public async Task Changes_show_locally_at_once_and_reach_the_server_in_order()
    {
        var parent = _tasks.Create("Parent");
        var child = _tasks.Create("Child", parent);
        _tasks.Patch(parent, "notes", "n");
        Assert.Equal(2, _tasks.Local().Count);
        Assert.Empty(_tasks.Server);

        Assert.Null(await _tasks.DrainAsync());

        Assert.Equal(["create", "create", "patch"], _tasks.Sent.Select(e => e.Op));
        Assert.Equal("real-1", Text(_tasks.Server["real-2"], "parent"));
        AssertSame();

        // The screen may still hold the temporary ID.
        _tasks.Patch(child, "title", "Renamed");
        _tasks.Move(child, null);
        await _tasks.DrainAsync();
        Assert.Equal("Renamed", Text(_tasks.Server["real-2"], "title"));
        AssertSame();
    }

    [Fact]
    public async Task Back_to_back_edits_are_sent_as_one()
    {
        var id = _tasks.Create("a");
        _tasks.Patch(id, "title", "b");
        await _tasks.DrainAsync();
        Assert.Single(_tasks.Sent);

        _tasks.Patch("real-1", "title", "c");
        _tasks.Patch("real-1", "notes", "n");
        _tasks.Patch("real-1", "title", "d");
        _tasks.Patch("real-1", "notes", null);
        await _tasks.DrainAsync();

        Assert.Equal(2, _tasks.Sent.Count);
        Assert.Equal("""{"title":"d","notes":null}""", _tasks.Sent[1].Payload);
        AssertSame();
    }

    [Fact]
    public async Task Edits_are_not_combined_past_another_item_or_into_one_that_was_sent()
    {
        var a = _tasks.Create("a");
        _tasks.Create("b");
        _tasks.Patch(a, "title", "a2");
        Assert.Equal(3, _tasks.Outbox.List(_tasks.Account).Count);
        await _tasks.DrainAsync();

        _tasks.Before = _ => new SendOutcome.Retry("503");
        _tasks.Patch("real-1", "title", "a3");
        await _tasks.DrainAsync();
        _tasks.Patch("real-1", "title", "a4");
        Assert.Equal(2, _tasks.Outbox.List(_tasks.Account).Count);
    }

    [Fact]
    public async Task Retries_wait_2_seconds_doubling_to_5_minutes_and_hold_back_later_changes()
    {
        _tasks.Create("a");
        _tasks.Create("b");
        _tasks.Before = _ => throw new HttpRequestException();

        var waits = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var next = await _tasks.DrainAsync();
            waits.Add((next!.Value - _tasks.Time.GetUtcNow()).TotalSeconds);
            _tasks.Time.SetUtcNow(next.Value);
        }

        Assert.Equal([2, 4, 8, 16, 32, 64, 128, 256, 300, 300], waits);
        Assert.All(_tasks.Sent, e => Assert.Contains("\"a\"", e.Payload));

        _tasks.Before = _ => null;
        Assert.Null(await _tasks.DrainAsync());
        AssertSame();
    }

    [Fact]
    public async Task Longer_wait_asked_for_by_Google_is_kept()
    {
        _tasks.Create("a");
        _tasks.Before = _ => new SendOutcome.Retry("429", TimeSpan.FromMinutes(10));
        Assert.Equal(_tasks.Time.GetUtcNow() + TimeSpan.FromMinutes(10), await _tasks.DrainAsync());
    }

    [Fact]
    public async Task Refused_change_is_undone_but_later_changes_stay()
    {
        await CreateOnServer("a");
        _tasks.Patch("real-1", "title", "bad");
        _tasks.Move("real-1", null);
        _tasks.Patch("real-1", "notes", "good");
        _tasks.Before = e => e.Payload.Contains("bad") ? new SendOutcome.Rejected("400") : null;

        await _tasks.DrainAsync();

        Assert.Equal("a", Text(_tasks.Local()["real-1"], "title"));
        Assert.Equal("good", Text(_tasks.Server["real-1"], "notes"));
        Assert.Equal("400", Assert.Single(_tasks.Failures).Error);
        AssertSame();
    }

    [Fact]
    public async Task Refused_create_undoes_what_depends_on_it_and_all_of_it_can_be_retried()
    {
        await CreateOnServer("existing");
        var parent = _tasks.Create("bad");
        var child = _tasks.Create("child", parent);
        _tasks.Patch(child, "notes", "n");
        _tasks.Move("real-1", child);
        _tasks.Create("unrelated");
        _tasks.Before = e => e.Payload.Contains("bad") ? new SendOutcome.Rejected("400") : null;

        await _tasks.DrainAsync();

        Assert.Equal(["existing", "unrelated"], _tasks.Local().Values.Select(i => Text(i, "title")).Order());
        Assert.Null(_tasks.Local()["real-1"]["parent"]);
        Assert.Equal(3, _tasks.Failures.Count);
        AssertSame();

        _tasks.Before = _ => null;
        _tasks.Outbox.RetryFailed(_tasks.Failures[0].Id);
        Assert.Equal(4, _tasks.Local().Count);
        await _tasks.DrainAsync();

        Assert.Equal(4, _tasks.Server.Count);
        Assert.Equal("n", Text(_tasks.Server.Values.Single(i => Text(i, "title") == "child"), "notes"));
        Assert.Empty(_tasks.Outbox.List(_tasks.Account));
        AssertSame();
    }

    [Fact]
    public async Task Edits_on_two_devices_merge_field_by_field()
    {
        await CreateOnServer("a");
        _tasks.EditOnServer("real-1", "notes", "from the phone");
        _tasks.Patch("real-1", "title", "from the PC");
        _tasks.Move("real-1", null);

        await _tasks.DrainAsync();

        Assert.Equal("from the PC", Text(_tasks.Server["real-1"], "title"));
        Assert.Equal("from the phone", Text(_tasks.Server["real-1"], "notes"));
        Assert.Empty(_tasks.Failures);
        AssertSame();
    }

    [Fact]
    public async Task Edits_to_an_item_deleted_elsewhere_are_dropped_with_it()
    {
        await CreateOnServer("a");
        _tasks.Server.Clear();
        _tasks.Patch("real-1", "title", "b");
        _tasks.Move("real-1", null);

        await _tasks.DrainAsync();

        Assert.Equal(2, _tasks.Failures.Count);
        Assert.Empty(_tasks.Local());
    }

    [Fact]
    public async Task Version_fetched_by_a_sync_keeps_queued_edits_on_top()
    {
        await CreateOnServer("a");
        _tasks.Patch("real-1", "title", "mine");
        _tasks.EditOnServer("real-1", "notes", "theirs");
        _tasks.Database.Write(tx => _tasks.Outbox.WriteServerItem(tx, _tasks.Account, "task", "real-1", _tasks.Server["real-1"].ToJsonString()));

        Assert.Equal("mine", Text(_tasks.Local()["real-1"], "title"));
        Assert.Equal("theirs", Text(_tasks.Local()["real-1"], "notes"));
        await _tasks.DrainAsync();
        Assert.Equal(2, _tasks.Sent.Count); // No conflict: the queued edit was moved onto the new version.
        AssertSame();
    }

    [Fact]
    public async Task Delayed_change_waits_its_time_without_holding_up_others()
    {
        var due = _tasks.Time.GetUtcNow() + TimeSpan.FromMinutes(5);
        var later = LocalId.New();
        _tasks.Outbox.Enqueue(new(_tasks.Account, "task", later, OutboxOps.Create, """{"title":"later"}""", NotBefore: due));
        _tasks.Move(later, null);
        _tasks.Create("child of later", later);
        _tasks.Create("now");

        Assert.Equal(due, await _tasks.DrainAsync());
        Assert.Equal("now", Text(Assert.Single(_tasks.Server).Value, "title"));

        _tasks.Time.SetUtcNow(due);
        Assert.Null(await _tasks.DrainAsync());
        Assert.Equal(3, _tasks.Server.Count);
        AssertSame();
    }

    [Fact]
    public async Task Entry_left_half_sent_by_a_crash_is_sent_again()
    {
        _tasks.Create("a");
        _tasks.Database.Write(tx => tx.Execute("UPDATE outbox SET state = 'Sending', attempts = 1"));
        Assert.Null(await _tasks.DrainAsync());
        AssertSame();
    }

    [Fact]
    public async Task Sign_in_and_network_problems_leave_the_change_queued()
    {
        _tasks.Create("a");
        _tasks.Before = _ => throw new SignInRequiredException(_tasks.Account);
        await Assert.ThrowsAsync<SignInRequiredException>(_tasks.DrainAsync);
        Assert.Equal((OutboxState.Pending, 0), Queued());

        _tasks.Before = _ => throw new OfflineException();
        await Assert.ThrowsAsync<OfflineException>(_tasks.DrainAsync);
        Assert.Equal((OutboxState.Pending, 1), Queued());

        (OutboxState, int) Queued() => _tasks.Outbox.List(_tasks.Account).Select(e => (e.State, e.Attempts)).Single();
    }

    private async Task CreateOnServer(string title)
    {
        _tasks.Create(title);
        await _tasks.DrainAsync();
    }

    private static string? Text(JsonObject item, string field) => item[field]?.GetValue<string>();

    private void AssertSame() => Assert.Equal(
        _tasks.Server.OrderBy(p => p.Key).Select(p => (p.Key, Sorted(p.Value))),
        _tasks.Local().OrderBy(p => p.Key).Select(p => (p.Key, Sorted(p.Value))));

    private static string Sorted(JsonObject item) => string.Join(",", item.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));

    public void Dispose() => _tasks.Dispose();
}
