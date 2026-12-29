using MySuite.Core;

namespace MySuite.Storage.Tests;

public sealed class DatabaseTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mysuite-").FullName;
    private readonly List<Database> _open = [];

    private static readonly MigrationSet App = new("app", [new(1, "notes", "CREATE TABLE notes(id TEXT);")]);

    private Database Open(params MigrationSet[] sets)
    {
        var database = new Database(Path.Combine(_folder, "app.db"), sets);
        _open.Add(database);
        return database;
    }

    private static List<string> Schema(Database database) =>
        database.Read(tx => tx.Query("SELECT coalesce(sql, name) FROM sqlite_schema ORDER BY name", r => r.GetString(0)));

    [Fact]
    public void Second_run_applies_nothing_and_changes_nothing()
    {
        var first = Open(App);
        Assert.Equal(4, first.MigrationsApplied);
        var schema = Schema(first);

        var second = Open(App);
        Assert.Equal(0, second.MigrationsApplied);
        Assert.Equal(schema, Schema(second));
    }

    [Fact]
    public void Only_new_migrations_run_on_an_existing_database()
    {
        Open(App).Write(tx => tx.Execute("INSERT INTO notes VALUES('kept')"));

        var upgraded = Open(App with { Migrations = [.. App.Migrations, new(2, "text", "ALTER TABLE notes ADD COLUMN text TEXT;")] });

        Assert.Equal(1, upgraded.MigrationsApplied);
        Assert.Equal(["kept"], upgraded.Read(tx => tx.Query("SELECT id FROM notes WHERE text IS NULL", r => r.GetString(0))));
    }

    [Fact]
    public void Failed_migration_leaves_the_database_as_it_was()
    {
        var schema = Schema(Open(App));
        var broken = App with { Migrations = [.. App.Migrations, new(2, "bad", "CREATE TABLE half(id TEXT); NOT SQL;")] };

        Assert.ThrowsAny<Exception>(() => Open(broken));
        Assert.Equal(schema, Schema(Open(App)));
    }

    [Fact]
    public void Database_from_a_newer_version_is_refused()
    {
        Open(App);
        Assert.Throws<InvalidOperationException>(() => Open(App with { Migrations = [] }));
    }

    [Fact]
    public void Misnumbered_migrations_are_refused() =>
        Assert.Throws<ArgumentException>(() => Open(new MigrationSet("app", [new(2, "gap", "SELECT 1;")])));

    [Fact]
    public void Accounts_round_trip()
    {
        var one = new Account(new("1"), "a@example.com", "Zoë", "https://example.com/p.png");
        var two = new Account(new("2"), "b@example.com", "B");
        var store = new AccountStore(Open());
        store.Save(two);
        store.Save(one);
        store.SetStatus(two.Id, AccountStatus.SignInAgain);

        Assert.Equal([one, two with { Status = AccountStatus.SignInAgain }], new AccountStore(Open()).List());

        store.Save(one with { Email = "new@example.com" });
        Assert.Equal(2, store.List().Count);
        Assert.Contains(store.List(), a => a.Email == "new@example.com");
    }

    [Fact]
    public void Removing_an_account_removes_only_its_rows()
    {
        var database = Open();
        var store = new AccountStore(database);
        foreach (var id in new[] { "1", "2" })
        {
            store.Save(new(new(id), $"{id}@example.com", id));
            database.Write(tx => tx.Execute("INSERT INTO sync_state VALUES($a, 'k', 'v')", ("$a", id)));
            database.Write(tx => OutboxTable.Insert(tx, Entry(new(id))));
        }

        store.Remove(new("1"));

        Assert.Equal(["2"], database.Read(tx => tx.Query("SELECT account FROM sync_state", r => r.GetString(0))));
        Assert.Empty(database.Read(tx => OutboxTable.List(tx, new("1"))));
        Assert.Single(database.Read(tx => OutboxTable.List(tx, new("2"))));
    }

    [Fact]
    public void Outbox_entries_round_trip()
    {
        var database = Open();
        new AccountStore(database).Save(new(new("1"), "a@example.com", "A"));
        var entry = Entry(new("1")) with { Base = "{}", Attempts = 3, Error = "e", State = OutboxState.Failed };

        var id = database.Write(tx => OutboxTable.Insert(tx, entry));
        Assert.Equal(entry with { Id = id }, database.Read(tx => OutboxTable.Find(tx, id)));

        var changed = entry with { Id = id, Payload = "{\"a\":1}", Base = null, State = OutboxState.Pending };
        database.Write(tx => OutboxTable.Update(tx, changed));
        Assert.Equal(changed, database.Read(tx => OutboxTable.Find(tx, id)));
    }

    [Fact]
    public void Failed_write_rolls_back()
    {
        var database = Open(App);
        Assert.Throws<InvalidOperationException>(() => database.Write(tx =>
        {
            tx.Execute("INSERT INTO notes VALUES('x')");
            throw new InvalidOperationException();
        }));
        Assert.Empty(database.Read(tx => tx.Query("SELECT id FROM notes", r => r.GetString(0))));
    }

    private static OutboxEntry Entry(AccountId account)
    {
        var time = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_123);
        return new(0, account, "task", "t1", "patch", "{}", null, time, 0, time, time, OutboxState.Pending, null);
    }

    public void Dispose()
    {
        _open.ForEach(d => d.Dispose());
        Directory.Delete(_folder, recursive: true);
    }
}
