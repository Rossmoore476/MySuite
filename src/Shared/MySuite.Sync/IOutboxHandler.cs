using Microsoft.Data.Sqlite;
using MySuite.Core;
using MySuite.Storage;

namespace MySuite.Sync;

/// <summary>What came of sending one change to Google.</summary>
public abstract record SendOutcome
{
    private SendOutcome() { }

    /// <param name="ServerItem">The item as Google now has it, or null if it no longer exists there.</param>
    /// <param name="RealId">For a create, the ID Google gave the item.</param>
    public sealed record Done(string? ServerItem, string? RealId = null) : SendOutcome;

    /// <summary>No answer, too many requests or server trouble: try again later.</summary>
    public sealed record Retry(string Reason, TimeSpan? After = null) : SendOutcome;

    /// <summary>Someone else changed the item first.</summary>
    /// <param name="ServerItem">The item as Google has it now, or null if it was deleted there.</param>
    public sealed record Conflict(string? ServerItem) : SendOutcome;

    /// <summary>Google won't accept this change, however often it's sent.</summary>
    public sealed record Rejected(string Reason) : SendOutcome;
}

/// <summary>
/// What an app supplies so its changes can go through the outbox. The database methods run inside
/// the outbox's transaction and must only use the <c>tx</c> they're given.
/// </summary>
public interface IOutboxHandler
{
    /// <summary>
    /// Sends one change. Connection failures may simply be thrown. If the item to delete is already gone, that's Done.
    /// </summary>
    Task<SendOutcome> SendAsync(OutboxEntry entry, CancellationToken ct);

    /// <summary>The local copy of an item in Google's JSON form, version (etag) included, or null if there's none.</summary>
    string? ReadItem(SqliteTransaction tx, AccountId account, string kind, string id);

    /// <summary>Replaces the local copy with Google's version, or deletes it when <paramref name="serverItem"/> is null.</summary>
    void WriteServerItem(SqliteTransaction tx, AccountId account, string kind, string id, string? serverItem);

    /// <summary>Applies a change to the local copy. It can run again after the server's version was written.</summary>
    void ApplyLocal(SqliteTransaction tx, OutboxEntry entry);

    /// <summary>Changes an item's ID, both on the item and wherever other local rows refer to it.</summary>
    void RenameItem(SqliteTransaction tx, AccountId account, string kind, string temporaryId, string realId);
}
