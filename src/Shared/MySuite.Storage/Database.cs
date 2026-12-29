using Microsoft.Data.Sqlite;

namespace MySuite.Storage;

/// <summary>One app's SQLite file. Safe to use from any thread: each call takes its own pooled connection.</summary>
public sealed class Database : IDisposable
{
    private readonly string _connectionString;
    private readonly bool _durable;

    /// <param name="durable">
    /// Waits for the disk on every commit, so a queued change survives a power cut. Tests turn it off for speed.
    /// </param>
    public Database(string path, IEnumerable<MigrationSet>? appMigrations = null, bool durable = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _durable = durable;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            DefaultTimeout = 30,
        }.ToString();

        try
        {
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode = WAL";
                command.ExecuteNonQuery();
            }
            MigrationsApplied = Write(tx =>
                new[] { SharedMigrations.Set }.Concat(appMigrations ?? []).Sum(set => Migrator.Run(tx, set)));
        }
        catch
        {
            Dispose(); // Otherwise the pooled connection would keep the file locked.
            throw;
        }
    }

    /// <summary>How many migrations ran when this database was opened; 0 when it was already up to date.</summary>
    public int MigrationsApplied { get; }

    public T Read<T>(Func<SqliteTransaction, T> read)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: true);
        return read(tx);
    }

    /// <summary>Runs one write transaction; an exception rolls all of it back.</summary>
    public T Write<T>(Func<SqliteTransaction, T> write)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        var result = write(tx);
        tx.Commit();
        return result;
    }

    public void Write(Action<SqliteTransaction> write) => Write(tx => { write(tx); return 0; });

    public void Dispose()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = _durable ? "PRAGMA synchronous = FULL" : "PRAGMA synchronous = OFF";
        command.ExecuteNonQuery();
        return connection;
    }
}
