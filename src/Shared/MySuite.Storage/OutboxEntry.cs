using Microsoft.Data.Sqlite;
using MySuite.Core;

namespace MySuite.Storage;

public enum OutboxState
{
    Pending,
    Sending,

    /// <summary>Google refused it. The local change was undone; the entry stays so the user can retry.</summary>
    Failed,
}

/// <param name="Payload">What the change sets, as a JSON object.</param>
/// <param name="Base">The item as last seen from Google, or null if Google has never had it.</param>
/// <param name="NotBefore">Deliberate delay (undo send, schedule send, snooze); later entries may overtake it.</param>
/// <param name="NextTry">Retry delay; later entries wait behind it.</param>
public sealed record OutboxEntry(
    long Id, AccountId Account, string EntityKind, string EntityId, string Op, string Payload, string? Base,
    DateTimeOffset Created, int Attempts, DateTimeOffset NotBefore, DateTimeOffset NextTry, OutboxState State, string? Error);

/// <summary>Plain reads and writes of the outbox table. The rules live in MySuite.Sync.</summary>
public static class OutboxTable
{
    private const string Columns =
        "id, account, entity_kind, entity_id, op, payload, base, created, attempts, not_before, next_try, state, error";

    public static List<OutboxEntry> List(SqliteTransaction tx, AccountId account) => tx.Query(
        $"SELECT {Columns} FROM outbox WHERE account = $account ORDER BY id", Map, ("$account", account.Value));

    public static OutboxEntry? Find(SqliteTransaction tx, long id) => tx.Query(
        $"SELECT {Columns} FROM outbox WHERE id = $id", Map, ("$id", id)).SingleOrDefault();

    /// <summary>Adds an entry at the end of the queue; its <c>Id</c> is ignored and the new one returned.</summary>
    public static long Insert(SqliteTransaction tx, OutboxEntry entry) => tx.Query("""
        INSERT INTO outbox(account, entity_kind, entity_id, op, payload, base, created, attempts, not_before, next_try, state, error)
        VALUES($account, $kind, $entity, $op, $payload, $base, $created, $attempts, $notBefore, $nextTry, $state, $error)
        RETURNING id
        """, r => r.GetInt64(0), Args(entry))[0];

    public static void Update(SqliteTransaction tx, OutboxEntry entry) => tx.Execute("""
        UPDATE outbox SET account = $account, entity_kind = $kind, entity_id = $entity, op = $op, payload = $payload,
            base = $base, created = $created, attempts = $attempts, not_before = $notBefore, next_try = $nextTry,
            state = $state, error = $error
        WHERE id = $id
        """, [("$id", entry.Id), .. Args(entry)]);

    public static void Delete(SqliteTransaction tx, long id) =>
        tx.Execute("DELETE FROM outbox WHERE id = $id", ("$id", id));

    private static (string, object?)[] Args(OutboxEntry e) =>
    [
        ("$account", e.Account.Value), ("$kind", e.EntityKind), ("$entity", e.EntityId), ("$op", e.Op),
        ("$payload", e.Payload), ("$base", e.Base), ("$created", e.Created), ("$attempts", e.Attempts),
        ("$notBefore", e.NotBefore), ("$nextTry", e.NextTry), ("$state", e.State.ToString()), ("$error", e.Error),
    ];

    private static OutboxEntry Map(SqliteDataReader r) => new(
        r.GetInt64(0), new(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetNullableString(6), r.GetTime(7), r.GetInt32(8), r.GetTime(9), r.GetTime(10),
        Enum.Parse<OutboxState>(r.GetString(11)), r.GetNullableString(12));
}
