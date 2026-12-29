using System.Text.Json.Nodes;
using MySuite.Storage;

namespace MySuite.Sync.Tests;

/// <summary>
/// Replays random edits made offline, between and during sends, over a connection that keeps failing, and
/// checks both copies against a plain in-memory model of what the user did.
/// </summary>
public sealed class RandomOfflineTests
{
    private const int Sequences = 1000;

    private sealed class Model
    {
        public string Title = "";
        public string? Notes;
        public Model? Parent;
        public string Id = "";
    }

    // Four independent groups, each with its own database, so they run side by side.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Server_ends_up_with_exactly_what_the_user_did(int group)
    {
        using var tasks = new FakeTasks();
        for (var seed = group; seed < Sequences; seed += 4)
        {
            tasks.SignIn(new($"{seed}"));
            await ReplayAsync(tasks, seed);
        }
    }

    private static async Task ReplayAsync(FakeTasks tasks, int seed)
    {
        var random = new Random(seed);
        var model = new List<Model>();
        var titles = 0;

        void UserDoesSomething()
        {
            var item = model.Count > 0 ? model[random.Next(model.Count)] : null;
            var roots = model.Where(m => m.Parent is null && m != item).ToList();
            var parent = roots.Count > 0 && random.Next(2) == 0 ? roots[random.Next(roots.Count)] : null;
            var hasChildren = item is not null && model.Any(m => m.Parent == item);
            switch (item is null ? 0 : random.Next(7))
            {
                case 0 or 1:
                    var added = new Model { Title = $"t{++titles}", Parent = parent };
                    added.Id = tasks.Create(added.Title, parent?.Id);
                    model.Add(added);
                    break;
                case 2:
                    item!.Title = $"t{++titles}";
                    tasks.Patch(item.Id, "title", item.Title);
                    break;
                case 3 or 4:
                    item!.Notes = random.Next(3) == 0 ? null : $"n{random.Next(100)}";
                    tasks.Patch(item.Id, "notes", item.Notes);
                    break;
                case 5 when !hasChildren:
                    item!.Parent = parent;
                    tasks.Move(item.Id, parent?.Id);
                    break;
                case 6 when !hasChildren:
                    model.Remove(item!);
                    tasks.Delete(item!.Id);
                    break;
            }
        }

        // Requests fail on the way there, or on the way back after the server did the work. A lost answer to a
        // create would make a duplicate (a known limit, see Outbox), so that one case is left out.
        tasks.Before = _ =>
        {
            if (random.Next(4) == 0) UserDoesSomething();
            return random.Next(4) == 0 ? new SendOutcome.Retry("lost request") : null;
        };
        tasks.After = (entry, outcome) =>
            entry.Op != OutboxOps.Create && random.Next(5) == 0 ? new SendOutcome.Retry("lost answer") : outcome;

        for (var step = random.Next(5, 30); step > 0; step--)
        {
            UserDoesSomething();
            if (random.Next(6) == 0) await SendAsync();
        }

        (tasks.Before, tasks.After) = (_ => null, (_, outcome) => outcome);
        for (var rounds = 0; await SendAsync(); rounds++) Assert.True(rounds < 100, $"Seed {seed}: the outbox never empties.");

        var expected = model.Select(m => Describe(m.Title, m.Notes, m.Parent?.Title)).Order().ToList();
        Assert.True(tasks.Failures.Count == 0, $"Seed {seed}: a change was refused.");
        Assert.Empty(tasks.Outbox.List(tasks.Account));
        AssertMatches("server", tasks.Server);
        AssertMatches("local copy", tasks.Local());
        Assert.Equal(tasks.Server.Keys.Order(), tasks.Local().Keys.Order());

        async Task<bool> SendAsync()
        {
            if (await tasks.DrainAsync() is not { } next) return false;
            tasks.Time.SetUtcNow(next);
            return true;
        }

        void AssertMatches(string side, Dictionary<string, JsonObject> items)
        {
            var actual = items.Values.Select(i => Describe(Text(i, "title"), Text(i, "notes"),
                Text(i, "parent") is { } parent ? Text(items[parent], "title") : null)).Order().ToList();
            Assert.True(expected.SequenceEqual(actual),
                $"Seed {seed}, {side}:\nexpected {string.Join("; ", expected)}\nactual   {string.Join("; ", actual)}");
        }
    }

    private static string? Text(JsonObject item, string field) => item[field]?.GetValue<string>();

    private static string Describe(string? title, string? notes, string? parent) => $"{title}/{notes}/{parent}";
}
