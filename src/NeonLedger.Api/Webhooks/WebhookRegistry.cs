using Microsoft.EntityFrameworkCore;
using NeonLedger.Data;
using NeonLedger.Events;

namespace NeonLedger.Webhooks;

/// <summary>Adds, lists, pauses, resumes and removes subscriptions. Used by the <c>webhooks</c> command.</summary>
public sealed class WebhookRegistry(LedgerDbContext db, EventLog events, TimeProvider clock)
{
    public static readonly IReadOnlyList<string> KnownTypes =
    [
        EventTypes.TransactionPosted,
        EventTypes.PaymentCreated,
        EventTypes.PaymentSettled,
        EventTypes.PaymentCanceled,
        EventTypes.PaymentReturned,
    ];

    /// <summary>
    /// Why a URL cannot be subscribed, or null if it can. It must be https, except on this
    /// machine, where http is allowed so a receiver can be tried locally.
    /// </summary>
    public static string? WhyNot(string url)
    {
        if (url.Length > WebhookSubscription.MaxUrlLength || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "A webhook URL is an absolute address such as https://example.com/hooks.";
        }

        var local = uri.IsLoopback;
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && local)
            ? null
            : "A webhook URL must be https. Plain http is accepted only for this machine.";
    }

    /// <summary>The event types in <paramref name="types"/> the ledger does not emit.</summary>
    public static IReadOnlyList<string> Unknown(IEnumerable<string> types) => [.. types.Except(KnownTypes)];

    /// <param name="url">Where to send events. Checked with <see cref="WhyNot"/> first.</param>
    /// <param name="eventTypes">The types to send. Null for all.</param>
    /// <param name="callerId">Send only this caller's events. Null for every caller's.</param>
    /// <param name="fromStart">Send everything the feed holds. Otherwise only what happens from now on.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    public async Task<WebhookSubscription> AddAsync(string url, string[]? eventTypes, Guid? callerId, bool fromStart, CancellationToken cancellationToken)
    {
        var after = fromStart ? EventCursor.Start : await events.EndAsync(cancellationToken);
        var subscription = WebhookSubscription.Create(url, eventTypes, callerId, after, clock.GetUtcNow());
        db.WebhookSubscriptions.Add(subscription);
        await db.SaveChangesAsync(cancellationToken);
        return subscription;
    }

    /// <summary>The id of the caller with this name, or null if there is none.</summary>
    public async Task<Guid?> FindCallerAsync(string name, CancellationToken cancellationToken) =>
        await db.Callers.Where(c => c.Name == name).Select(c => (Guid?)c.Id).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The names of the callers some subscriptions are limited to, by caller id.</summary>
    public Task<Dictionary<Guid, string>> CallerNamesAsync(CancellationToken cancellationToken) =>
        db.Callers.AsNoTracking()
            .Where(c => db.WebhookSubscriptions.Any(s => s.CallerId == c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);

    public Task<List<WebhookSubscription>> ListAsync(CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.AsNoTracking()
            .Where(s => s.Status != WebhookStatus.Removed)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

    /// <summary>How many events the feed holds that a subscription has not got to yet, wanted or not.</summary>
    public Task<int> WaitingAsync(WebhookSubscription subscription, CancellationToken cancellationToken) =>
        events.CountAfterAsync(subscription.Cursor, subscription.CallerId, cancellationToken);

    public Task<List<WebhookAttempt>> RecentAttemptsAsync(Guid id, int count, CancellationToken cancellationToken) =>
        db.WebhookAttempts.AsNoTracking()
            .Where(a => a.SubscriptionId == id)
            .OrderByDescending(a => a.Id)
            .Take(count)
            .ToListAsync(cancellationToken);

    /// <summary>Applies a change to one subscription. False if there is no such subscription.</summary>
    public async Task<bool> ChangeAsync(Guid id, Action<WebhookSubscription, DateTimeOffset> change, CancellationToken cancellationToken)
    {
        while (true)
        {
            var subscription = await db.WebhookSubscriptions.SingleOrDefaultAsync(s => s.Id == id && s.Status != WebhookStatus.Removed, cancellationToken);
            if (subscription is null)
            {
                return false;
            }

            change(subscription, clock.GetUtcNow());
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                // A worker took the lease between the read and the save. Read it again.
                db.ChangeTracker.Clear();
            }
        }
    }
}
