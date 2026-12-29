using Microsoft.Data.Sqlite;

namespace MySuite.Storage;

/// <summary>One numbered schema change. Once released, a migration is never edited; add a new one.</summary>
public sealed record Migration(int Number, string Name, string Sql);

/// <summary>
/// A numbered list of migrations. The shared tables and each app's own tables are separate sets,
/// so both can grow without clashing over numbers.
/// </summary>
public sealed record MigrationSet(string Name, IReadOnlyList<Migration> Migrations);

internal static class Migrator
{
    /// <summary>Applies whatever hasn't run yet and returns how many migrations that was.</summary>
    public static int Run(SqliteTransaction tx, MigrationSet set)
    {
        for (var i = 0; i < set.Migrations.Count; i++)
        {
            if (set.Migrations[i].Number != i + 1)
                throw new ArgumentException($"Migrations in '{set.Name}' must be numbered 1, 2, 3 with no gaps.");
        }

        tx.Execute("""
            CREATE TABLE IF NOT EXISTS schema_migrations(
                set_name TEXT NOT NULL, number INTEGER NOT NULL, name TEXT NOT NULL,
                PRIMARY KEY(set_name, number)) WITHOUT ROWID
            """);
        var current = tx.Query(
            "SELECT coalesce(max(number), 0) FROM schema_migrations WHERE set_name = $set",
            r => r.GetInt32(0), ("$set", set.Name))[0];
        if (current > set.Migrations.Count)
            throw new InvalidOperationException($"This database was made by a newer version of the app ('{set.Name}' is at {current}).");

        foreach (var migration in set.Migrations.Skip(current))
        {
            tx.Execute(migration.Sql);
            tx.Execute("INSERT INTO schema_migrations(set_name, number, name) VALUES($set, $number, $name)",
                ("$set", set.Name), ("$number", migration.Number), ("$name", migration.Name));
        }
        return set.Migrations.Count - current;
    }
}
