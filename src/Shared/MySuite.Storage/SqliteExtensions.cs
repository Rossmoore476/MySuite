using Microsoft.Data.Sqlite;

namespace MySuite.Storage;

public static class SqliteExtensions
{
    public static int Execute(this SqliteTransaction tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        using var command = Command(tx, sql, args);
        return command.ExecuteNonQuery();
    }

    public static List<T> Query<T>(
        this SqliteTransaction tx, string sql, Func<SqliteDataReader, T> map, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        using var command = Command(tx, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    public static string? GetNullableString(this SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetString(column);

    public static DateTimeOffset GetTime(this SqliteDataReader reader, int column) =>
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column));

    private static SqliteCommand Command(SqliteTransaction tx, string sql, ReadOnlySpan<(string Name, object? Value)> args)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args)
        {
            command.Parameters.AddWithValue(name, value switch
            {
                null => DBNull.Value,
                DateTimeOffset time => time.ToUnixTimeMilliseconds(),
                _ => value,
            });
        }
        return command;
    }
}
