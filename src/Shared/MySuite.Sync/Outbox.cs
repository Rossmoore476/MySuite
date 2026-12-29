using Microsoft.Data.Sqlite;
using MySuite.Core;
using MySuite.Storage;

namespace MySuite.Sync;

public static class OutboxOps
{
    /// <summary>The payload is the whole new item.</summary>
    public const string Create = "create";

    /// <summary>The payload holds only the changed fields; null clears one. Only these are ever combined.</summary>
    public const string Patch = "patch";
}

/// <param name="NotBefore">For undo send, schedule send and snooze. Other items' changes don't wait for it.</param>
public sealed record OutboxChange(
    AccountId Account, string Kind, string ItemId, string Op, string Payload, DateTimeOffset? NotBefore = null);

/// <summary>
/// The queue of changes on their way to Google. Every change is applied to the local copy and queued in one
/// transaction. The rule that keeps both sides right: the local copy is always Google's last known version
/// with the still-queued changes applied on top, in order.
/// </summary>
/// <remarks>
/// If the app stops, or the connection drops, after Google handled a create but before its answer arrived, the
/// create is sent again. A handler that can recognize the duplicate (Calendar lets the app choose the ID) should.
/// </remarks>
public sealed class Outbox(Database database, IOutboxHandler handler, TimeProvider? time = null)
{
    // A few conflicts in a row are normal when two devices edit one item; after that, slow down.
    private const int QuickConflictRetries = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Raised, on the calling thread, after changes were queued.</summary>
    public event Action<AccountId>? Queued;

    /// <summary>Raised when Google refused a change, for each entry whose local change was undone.</summary>
    public event Action<OutboxEntry>? Failed;

    /// <summary>Applies a change locally and queues it.</summary>
    public void Enqueue(OutboxChange change)
    {
        database.Write(tx => Enqueue(tx, change));
        Queued?.Invoke(change.Account);
    }

    public IReadOnlyList<OutboxEntry> List(AccountId account) => database.Read(tx => OutboxTable.List(tx, account));

    /// <summary>
    /// Writes a version of an item that a sync fetched from Google, keeping queued local changes on top.
    /// Sync workers must use this instead of writing the row themselves.
    /// </summary>
    public void WriteServerItem(SqliteTransaction tx, AccountId account, string kind, string id, string? serverItem)
    {
        handler.WriteServerItem(tx, account, kind, id, serverItem);
        foreach (var entry in Active(tx, account).Where(e => e.EntityKind == kind && e.EntityId == id))
        {
            var rebased = entry with { Base = serverItem };
            OutboxTable.Update(tx, rebased);
            handler.ApplyLocal(tx, rebased);
        }
    }

    /// <summary>Queues a refused change again, with the ones that failed only because they needed it.</summary>
    public void RetryFailed(long id)
    {
        var account = database.Write(tx =>
        {
            if (OutboxTable.Find(tx, id) is not { State: OutboxState.Failed } entry) return (AccountId?)null;
            var failed = OutboxTable.List(tx, entry.Account).Where(e => e.State == OutboxState.Failed);
            foreach (var again in WithDependents(entry, failed))
            {
                OutboxTable.Delete(tx, again.Id);
                Enqueue(tx, new(again.Account, again.EntityKind, again.EntityId, again.Op, again.Payload));
            }
            return entry.Account;
        });
        if (account is { } queued) Queued?.Invoke(queued);
    }

    /// <summary>Forgets a refused change.</summary>
    public void DismissFailed(long id) => database.Write(tx =>
    {
        if (OutboxTable.Find(tx, id)?.State == OutboxState.Failed) OutboxTable.Delete(tx, id);
    });

    /// <summary>Drops the wait before the next retry, for when the network is back or the user asks to sync now.</summary>
    internal void RetryNow(AccountId account) => database.Write(tx => tx.Execute(
        "UPDATE outbox SET next_try = 0 WHERE account = $account AND state = 'Pending'", ("$account", account.Value)));

    /// <summary>Puts back an entry that was being sent when the app stopped.</summary>
    internal void Recover(AccountId account) => database.Write(tx => tx.Execute(
        "UPDATE outbox SET state = 'Pending' WHERE account = $account AND state = 'Sending'", ("$account", account.Value)));

    /// <summary>The entry to send now, or else when to look again (null: not until something is queued).</summary>
    internal (OutboxEntry? Entry, DateTimeOffset? LookAgain) Next(AccountId account)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? lookAgain = null;
        var held = new List<OutboxEntry>();
        foreach (var entry in database.Read(tx => Active(tx, account)))
        {
            // Entries wait for a delayed one only if they're about the same item.
            if (entry.NotBefore > now)
            {
                held.Add(entry);
                lookAgain = Earliest(lookAgain, entry.NotBefore);
            }
            else if (held.Any(h => IsSameItem(h, entry) || DependsOn(entry, h)))
            {
                held.Add(entry);
            }
            else
            {
                return entry.NextTry > now ? (null, Earliest(lookAgain, entry.NextTry)) : (entry, null);
            }
        }
        return (null, lookAgain);
    }

    internal OutboxEntry MarkSending(OutboxEntry entry) => database.Write(tx =>
    {
        // Read again: a further edit may have been combined into it since.
        var sending = OutboxTable.Find(tx, entry.Id)! with { State = OutboxState.Sending, Attempts = entry.Attempts + 1 };
        OutboxTable.Update(tx, sending);
        return sending;
    });

    /// <summary>Puts an entry back in the queue. <paramref name="neverSent"/> means Google can't have seen it.</summary>
    internal void Release(OutboxEntry entry, bool neverSent) => Change(entry, current => current with
    {
        State = OutboxState.Pending,
        Attempts = neverSent ? entry.Attempts - 1 : entry.Attempts,
    });

    internal void Settle(OutboxEntry entry, SendOutcome outcome)
    {
        switch (outcome)
        {
            case SendOutcome.Done done:
                database.Write(tx => Finish(tx, entry, done));
                break;

            case SendOutcome.Retry retry:
                var wait = Backoff.After(entry.Attempts);
                if (retry.After > wait) wait = retry.After.Value;
                Change(entry, e => e with { State = OutboxState.Pending, NextTry = _time.GetUtcNow() + wait, Error = retry.Reason });
                break;

            case SendOutcome.Conflict { ServerItem: { } serverItem }:
                database.Write(tx =>
                {
                    if (OutboxTable.Find(tx, entry.Id) is not { } current) return;
                    // Only changed fields are in the payload, so sending it again on top of the
                    // new version merges the two edits field by field.
                    var delay = entry.Attempts <= QuickConflictRetries ? TimeSpan.Zero : Backoff.After(entry.Attempts - QuickConflictRetries);
                    OutboxTable.Update(tx, current with { State = OutboxState.Pending, NextTry = _time.GetUtcNow() + delay });
                    WriteServerItem(tx, entry.Account, entry.EntityKind, entry.EntityId, serverItem);
                });
                break;

            case SendOutcome.Conflict:
                Fail(entry, "It was deleted somewhere else.", deletedOnServer: true);
                break;

            case SendOutcome.Rejected rejected:
                Fail(entry, rejected.Reason, deletedOnServer: false);
                break;
        }
    }

    private void Enqueue(SqliteTransaction tx, OutboxChange change)
    {
        // The caller may still hold a temporary ID that Google has replaced since.
        var (itemId, payload) = (change.ItemId, change.Payload);
        foreach (var (temporary, real) in tx.Query(
            "SELECT temporary_id, real_id FROM temporary_ids WHERE account = $account AND instr($text, temporary_id) > 0",
            r => (r.GetString(0), r.GetString(1)), ("$account", change.Account.Value), ("$text", itemId + "\n" + payload)))
        {
            itemId = itemId.Replace(temporary, real, StringComparison.Ordinal);
            payload = payload.Replace(temporary, real, StringComparison.Ordinal);
        }

        var queue = Active(tx, change.Account);
        var earlier = queue.FirstOrDefault(e => e.EntityKind == change.Kind && e.EntityId == itemId);
        // With nothing queued for an item, its local copy is Google's last known version.
        var lastFromGoogle = earlier is null ? handler.ReadItem(tx, change.Account, change.Kind, itemId) : earlier.Base;
        var entry = new OutboxEntry(0, change.Account, change.Kind, itemId, change.Op, payload,
            lastFromGoogle, _time.GetUtcNow(), 0, change.NotBefore ?? DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, OutboxState.Pending, null);
        handler.ApplyLocal(tx, entry);

        // Back-to-back edits of one item become one request, unless the first may already have reached Google.
        if (change.Op == OutboxOps.Patch
            && queue.LastOrDefault() is { State: OutboxState.Pending, Attempts: 0, Op: OutboxOps.Create or OutboxOps.Patch } last
            && IsSameItem(last, entry) && last.NotBefore == entry.NotBefore)
        {
            OutboxTable.Update(tx, last with
            {
                Payload = last.Op == OutboxOps.Create ? JsonMerge.Apply(last.Payload, payload) : JsonMerge.Combine(last.Payload, payload),
            });
            return;
        }
        OutboxTable.Insert(tx, entry);
    }

    private void Finish(SqliteTransaction tx, OutboxEntry entry, SendOutcome.Done done)
    {
        OutboxTable.Delete(tx, entry.Id);
        var id = entry.EntityId;
        if (done.RealId is { } realId && realId != id)
        {
            tx.Execute("INSERT OR REPLACE INTO temporary_ids(account, temporary_id, real_id) VALUES($account, $temporary, $real)",
                ("$account", entry.Account.Value), ("$temporary", id), ("$real", realId));
            handler.RenameItem(tx, entry.Account, entry.EntityKind, id, realId);
            // Temporary IDs are random, so replacing the text can't hit anything else.
            tx.Execute("""
                UPDATE outbox SET entity_id = replace(entity_id, $temporary, $real),
                    payload = replace(payload, $temporary, $real), base = replace(base, $temporary, $real)
                WHERE account = $account
                """, ("$account", entry.Account.Value), ("$temporary", id), ("$real", realId));
            id = realId;
        }
        WriteServerItem(tx, entry.Account, entry.EntityKind, id, done.ServerItem);
    }

    // Undoes a refused change locally, with every later change that can't work without it.
    private void Fail(OutboxEntry entry, string reason, bool deletedOnServer)
    {
        var failed = database.Write(tx =>
        {
            if (OutboxTable.Find(tx, entry.Id) is not { } current) return [];
            var queue = Active(tx, entry.Account);
            var undone = WithDependents(current, queue);
            if (deletedOnServer) undone = [.. undone.Union(queue.Where(e => IsSameItem(e, current)))];

            undone = [.. undone.Select(e => e with
            {
                State = OutboxState.Failed,
                Error = reason,
                Base = deletedOnServer && IsSameItem(e, current) ? null : e.Base,
            })];
            foreach (var e in undone) OutboxTable.Update(tx, e);
            foreach (var item in undone.DistinctBy(e => (e.EntityKind, e.EntityId)))
                WriteServerItem(tx, item.Account, item.EntityKind, item.EntityId, item.Base);
            return undone;
        });
        foreach (var e in failed) Failed?.Invoke(e);
    }

    private void Change(OutboxEntry entry, Func<OutboxEntry, OutboxEntry> change) => database.Write(tx =>
    {
        // It's gone if the account was removed in the meantime.
        if (OutboxTable.Find(tx, entry.Id) is { } current) OutboxTable.Update(tx, change(current));
    });

    private static List<OutboxEntry> Active(SqliteTransaction tx, AccountId account) =>
        [.. OutboxTable.List(tx, account).Where(e => e.State != OutboxState.Failed)];

    private static List<OutboxEntry> WithDependents(OutboxEntry entry, IEnumerable<OutboxEntry> queue)
    {
        List<OutboxEntry> found = [entry];
        foreach (var later in queue.Where(e => e.Id > entry.Id))
        {
            if (found.Any(f => DependsOn(later, f))) found.Add(later);
        }
        return found;
    }

    private static bool IsSameItem(OutboxEntry a, OutboxEntry b) => a.EntityKind == b.EntityKind && a.EntityId == b.EntityId;

    // True if a change needs an item that only the other entry creates.
    private static bool DependsOn(OutboxEntry entry, OutboxEntry create) =>
        create.Op == OutboxOps.Create && LocalId.IsLocal(create.EntityId)
        && (entry.EntityId == create.EntityId || entry.Payload.Contains(create.EntityId, StringComparison.Ordinal));

    private static DateTimeOffset Earliest(DateTimeOffset? a, DateTimeOffset b) => a < b ? a.Value : b;
}
