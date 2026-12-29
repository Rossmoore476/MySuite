using MySuite.Core;

namespace MySuite.Sync;

/// <summary>Sends queued changes to Google, one at a time per account, in order.</summary>
public sealed class OutboxRunner(Outbox outbox, IOutboxHandler handler)
{
    internal Outbox Outbox => outbox;

    /// <summary>
    /// Sends everything that's due. Only one call per account may run at a time.
    /// Returns when to call again, or null if nothing is left waiting.
    /// </summary>
    /// <exception cref="OfflineException">The network went away; the change stays queued.</exception>
    /// <exception cref="SignInRequiredException">The account must sign in again; the change stays queued.</exception>
    public async Task<DateTimeOffset?> DrainAsync(AccountId account, CancellationToken ct = default)
    {
        outbox.Recover(account);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (next, lookAgain) = outbox.Next(account);
            if (next is null) return lookAgain;

            var entry = outbox.MarkSending(next);
            SendOutcome outcome;
            try
            {
                outcome = await handler.SendAsync(entry, ct);
            }
            catch (Exception e) when (e is OfflineException or SignInRequiredException || ct.IsCancellationRequested)
            {
                // An offline error can also mean the connection dropped halfway, so only a
                // refused sign-in proves that Google never handled the change.
                outbox.Release(entry, neverSent: e is SignInRequiredException);
                throw;
            }
            catch (Exception e)
            {
                outcome = new SendOutcome.Retry(e.GetType().Name);
            }
            outbox.Settle(entry, outcome);
        }
    }
}
