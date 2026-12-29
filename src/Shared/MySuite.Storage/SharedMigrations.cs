namespace MySuite.Storage;

internal static class SharedMigrations
{
    // Every table is keyed by account and cascades, so removing an account is one delete.
    public static readonly MigrationSet Set = new("shared",
    [
        new(1, "accounts", """
            CREATE TABLE accounts(
                id TEXT PRIMARY KEY, email TEXT NOT NULL, name TEXT NOT NULL,
                picture_url TEXT, status TEXT NOT NULL) WITHOUT ROWID;
            """),
        new(2, "sync state", """
            CREATE TABLE sync_state(
                account TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                key TEXT NOT NULL, value TEXT NOT NULL,
                PRIMARY KEY(account, key)) WITHOUT ROWID;
            """),
        new(3, "outbox", """
            CREATE TABLE outbox(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                entity_kind TEXT NOT NULL, entity_id TEXT NOT NULL,
                op TEXT NOT NULL, payload TEXT NOT NULL, base TEXT,
                created INTEGER NOT NULL, attempts INTEGER NOT NULL DEFAULT 0,
                not_before INTEGER NOT NULL DEFAULT 0, next_try INTEGER NOT NULL DEFAULT 0,
                state TEXT NOT NULL, error TEXT);
            CREATE INDEX outbox_by_account ON outbox(account, state, id);
            CREATE TABLE temporary_ids(
                account TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                temporary_id TEXT NOT NULL, real_id TEXT NOT NULL,
                PRIMARY KEY(account, temporary_id)) WITHOUT ROWID;
            """),
    ]);
}
