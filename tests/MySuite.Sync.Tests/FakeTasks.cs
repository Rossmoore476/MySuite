using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using MySuite.Core;
using MySuite.Storage;

namespace MySuite.Sync.Tests;

/// <summary>
/// A tiny tasks app: a local table, a fake server that keeps items in memory, and an outbox between them.
/// Its operations are create, patch, move (sets "parent") and delete.
/// </summary>
internal sealed class FakeTasks : IOutboxHandler, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mysuite-").FullName;
    private int _lastId;
    private int _lastVersion;

    public FakeTasks()
    {
        Database = new(Path.Combine(_folder, "tasks.db"),
            [new("tasks", [new(1, "tasks", "CREATE TABLE tasks(account TEXT, id TEXT, json TEXT, PRIMARY KEY(account, id))")])],
            durable: false);
        Outbox = new(Database, this, Time);
        Runner = new(Outbox, this);
        Outbox.Failed += Failures.Add;
        SignIn(Account);
    }

    public AccountId Account { get; private set; } = new("1");
    public FakeTimeProvider Time { get; } = new(new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
    public Database Database { get; }
    public Outbox Outbox { get; }
    public OutboxRunner Runner { get; }
    public List<OutboxEntry> Failures { get; } = [];
    public Dictionary<string, JsonObject> Server { get; private set; } = [];
    public List<OutboxEntry> Sent { get; } = [];

    /// <summary>Runs before the server handles a request; returning an outcome skips the server.</summary>
    public Func<OutboxEntry, SendOutcome?> Before { get; set; } = _ => null;

    /// <summary>Runs after the server handled a request; can replace its answer.</summary>
    public Func<OutboxEntry, SendOutcome, SendOutcome> After { get; set; } = (_, outcome) => outcome;

    public void SignIn(AccountId account)
    {
        Account = account;
        Server = [];
        Sent.Clear();
        new AccountStore(Database).Save(new(account, $"{account}@example.com", "Test"));
    }

    public string Create(string title, string? parent = null)
    {
        var id = LocalId.New();
        var item = new JsonObject { ["title"] = title };
        if (parent is not null) item["parent"] = parent;
        Enqueue(id, OutboxOps.Create, item);
        return id;
    }

    public void Patch(string id, string field, string? value) => Enqueue(id, OutboxOps.Patch, new() { [field] = value });

    public void Move(string id, string? parent) => Enqueue(id, "move", new() { ["parent"] = parent });

    public void Delete(string id) => Enqueue(id, "delete", []);

    public Task<DateTimeOffset?> DrainAsync() => Runner.DrainAsync(Account, TestContext.Current.CancellationToken);

    public Dictionary<string, JsonObject> Local() => Database.Read(tx => tx.Query(
            "SELECT id, json FROM tasks WHERE account = $account", r => (Id: r.GetString(0), Json: r.GetString(1)), ("$account", Account.Value)))
        .ToDictionary(r => r.Id, r => JsonNode.Parse(r.Json)!.AsObject());

    /// <summary>An edit made on another device.</summary>
    public void EditOnServer(string id, string field, string value) =>
        Server[id] = Stamp(JsonNode.Parse(JsonMerge.Apply(Server[id].ToJsonString(), new JsonObject { [field] = value }.ToJsonString()))!.AsObject());

    public Task<SendOutcome> SendAsync(OutboxEntry entry, CancellationToken ct)
    {
        Sent.Add(entry);
        return Task.FromResult(Before(entry) ?? After(entry, Handle(entry)));
    }

    private SendOutcome Handle(OutboxEntry entry)
    {
        var payload = JsonNode.Parse(entry.Payload)!.AsObject();
        if (payload["parent"] is { } parent && !Server.ContainsKey(parent.GetValue<string>()))
            return new SendOutcome.Rejected("no such parent");
        if (entry.Op == OutboxOps.Create)
        {
            var id = $"real-{++_lastId}";
            Server[id] = Stamp(payload);
            return new SendOutcome.Done(Server[id].ToJsonString(), id);
        }
        if (entry.Op == "delete")
        {
            Server.Remove(entry.EntityId);
            return new SendOutcome.Done(null);
        }
        if (!Server.TryGetValue(entry.EntityId, out var item)) return new SendOutcome.Conflict(null);
        // The etag check: the change must be based on the version the server has now.
        if (JsonNode.Parse(entry.Base!)!["etag"]!.GetValue<int>() != item["etag"]!.GetValue<int>())
            return new SendOutcome.Conflict(item.ToJsonString());
        Server[entry.EntityId] = Stamp(JsonNode.Parse(JsonMerge.Apply(item.ToJsonString(), entry.Payload))!.AsObject());
        return new SendOutcome.Done(Server[entry.EntityId].ToJsonString());
    }

    public string? ReadItem(SqliteTransaction tx, AccountId account, string kind, string id) => Find(tx, account, id);

    public void WriteServerItem(SqliteTransaction tx, AccountId account, string kind, string id, string? serverItem)
    {
        if (serverItem is null) tx.Execute("DELETE FROM tasks WHERE account = $account AND id = $id", ("$account", account.Value), ("$id", id));
        else Save(tx, account, id, serverItem);
    }

    public void ApplyLocal(SqliteTransaction tx, OutboxEntry entry)
    {
        if (entry.Op == OutboxOps.Create) Save(tx, entry.Account, entry.EntityId, entry.Payload);
        else if (entry.Op == "delete") WriteServerItem(tx, entry.Account, entry.EntityKind, entry.EntityId, null);
        else if (Find(tx, entry.Account, entry.EntityId) is { } item) Save(tx, entry.Account, entry.EntityId, JsonMerge.Apply(item, entry.Payload));
    }

    public void RenameItem(SqliteTransaction tx, AccountId account, string kind, string temporaryId, string realId) => tx.Execute("""
        UPDATE tasks SET id = replace(id, $old, $new), json = replace(json, $old, $new) WHERE account = $account
        """, ("$old", temporaryId), ("$new", realId), ("$account", account.Value));

    public void Dispose()
    {
        Database.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Enqueue(string id, string op, JsonObject payload) => Outbox.Enqueue(new(
        Account, "task", id, op, payload.ToJsonString()));

    private JsonObject Stamp(JsonObject item)
    {
        item["etag"] = ++_lastVersion;
        return item;
    }

    private static string? Find(SqliteTransaction tx, AccountId account, string id) => tx.Query(
        "SELECT json FROM tasks WHERE account = $account AND id = $id", r => r.GetString(0), ("$account", account.Value), ("$id", id)).SingleOrDefault();

    private static void Save(SqliteTransaction tx, AccountId account, string id, string json) => tx.Execute(
        "INSERT OR REPLACE INTO tasks(account, id, json) VALUES($account, $id, $json)", ("$account", account.Value), ("$id", id), ("$json", json));
}
