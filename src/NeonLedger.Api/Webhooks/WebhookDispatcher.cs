using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Domain;
using NeonLedger.Events;

namespace NeonLedger.Webhooks;

/// <summary>A delivery that did not go through.</summary>
public sealed record DeliveryFailure(Guid SubscriptionId, string Url, string Error, int ConsecutiveFailures, bool Paused, DateTimeOffset NextAttemptAt);

/// <summary>
/// What one pass of the dispatcher did. <paramref name="Backlog"/> is true when a
/// subscription used its whole turn and has more waiting.
/// </summary>
public sealed record DispatchResult(int Delivered, IReadOnlyList<DeliveryFailure> Failures, bool Backlog);

/// <summary>
/// Sends events to subscriptions.
///
/// It never holds a database transaction while it waits for a receiver. The event feed
/// holds events back while an older transaction is open, so a transaction left open for a
/// slow receiver would delay the feed for every reader. A subscription is claimed with a
/// lease instead: a row update that says "being delivered to, until this time". Another
/// worker skips a leased subscription, and takes over one whose lease has run out.
///
/// Delivery is at least once. The cursor is saved after each event the receiver accepts,
/// so a worker that dies between the two sends that one event again; the delivery header
/// names the event so a receiver can drop the repeat.
/// </summary>
public sealed class WebhookDispatcher(
    LedgerDbContext db,
    EventLog events,
    IHttpClientFactory http,
    TimeProvider clock,
    IOptions<WebhookOptions> options,
    IOptions<JsonOptions> json)
{
    public const string HttpClientName = "webhooks";
    public const string EventHeader = "Neon-Ledger-Event";
    public const string DeliveryHeader = "Neon-Ledger-Delivery";

    private const int PageSize = 50;

    private readonly WebhookOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = json.Value.SerializerOptions;

    /// <summary>Gives every subscription that has something waiting one turn, and returns when none is left.</summary>
    public async Task<DispatchResult> DeliverDueAsync(CancellationToken cancellationToken)
    {
        var delivered = 0;
        var backlog = false;
        var failures = new List<DeliveryFailure>();
        var served = new HashSet<Guid>();
        while (await ClaimAsync(served, cancellationToken) is { } subscription)
        {
            served.Add(subscription.Id);
            try
            {
                var turn = await DeliverAsync(subscription, cancellationToken);
                delivered += turn.Delivered;
                backlog |= turn.Backlog;
                failures.AddRange(turn.Failures);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The lease is gone: another worker took it over, or the subscription was
                // paused or removed. Either way this turn is over, and what it was about to
                // record is not recorded.
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stopping. Hand the subscription back now instead of leaving the lease to run out.
                await db.WebhookSubscriptions
                    .Where(s => s.Id == subscription.Id && s.LeaseId == subscription.LeaseId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), CancellationToken.None);
                throw;
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return new DispatchResult(delivered, failures, backlog);
    }

    /// <summary>
    /// Takes the lease on one subscription that is due, has an event waiting, and is not in
    /// another worker's hands. It is one statement, so choosing and claiming cannot come
    /// apart, and a worker with nothing to send writes nothing.
    /// </summary>
    private async Task<WebhookSubscription?> ClaimAsync(HashSet<Guid> alreadyServed, CancellationToken cancellationToken)
    {
        var now = Timestamps.ToStoredPrecision(clock.GetUtcNow());
        var until = now + _options.Lease;
        var leaseId = Guid.NewGuid();
        var served = alreadyServed.ToArray();
        var claimed = await db.WebhookSubscriptions
            .FromSql(
                $"""
                UPDATE webhook_subscriptions
                SET lease_until = {until}, lease_id = {leaseId}
                WHERE id = (
                    SELECT s.id FROM webhook_subscriptions s
                    WHERE s.status = 'active'
                      AND s.next_attempt_at <= {now}
                      AND (s.lease_until IS NULL OR s.lease_until < {now})
                      AND NOT (s.id = ANY ({served}))
                      AND EXISTS (
                          SELECT 1 FROM events e
                          WHERE (e.txid, e.id) > (s.cursor_txid, s.cursor_id)
                            AND e.txid < pg_snapshot_xmin(pg_current_snapshot())::text::bigint
                            AND (s.caller_id IS NULL OR e.owner_id = s.caller_id))
                    ORDER BY s.next_attempt_at, s.id
                    LIMIT 1
                    FOR UPDATE OF s SKIP LOCKED)
                RETURNING *
                """)
            .ToListAsync(cancellationToken);
        return claimed.SingleOrDefault();
    }

    /// <summary>
    /// One subscription's turn: its events in order until there are none, one fails, or the
    /// turn is used up. Every step is saved before the next, under the lease taken in
    /// <see cref="ClaimAsync"/>; a save after the lease was lost throws.
    /// </summary>
    private async Task<DispatchResult> DeliverAsync(WebhookSubscription subscription, CancellationToken cancellationToken)
    {
        var delivered = 0;
        var read = 0;
        while (read < _options.MaxEventsPerTurn)
        {
            var page = await events.ReadAsync(subscription.Cursor, Math.Min(PageSize, _options.MaxEventsPerTurn - read), subscription.CallerId, cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            read += page.Count;
            foreach (var next in page)
            {
                if (!subscription.Wants(next.Type))
                {
                    subscription.MovePast(next.Cursor);
                    continue;
                }

                var (statusCode, error, took) = await SendAsync(subscription, next, cancellationToken);
                var now = clock.GetUtcNow();
                db.WebhookAttempts.Add(WebhookAttempt.Record(subscription, next, statusCode, error, took, now));
                if (error is not null)
                {
                    subscription.Failed(error, now, _options.PauseAfterFailures);
                    await db.SaveChangesAsync(cancellationToken);
                    var failure = new DeliveryFailure(
                        subscription.Id,
                        subscription.Url,
                        error,
                        subscription.ConsecutiveFailures,
                        subscription.Status == WebhookStatus.Paused,
                        subscription.NextAttemptAt);
                    return new DispatchResult(delivered, [failure], Backlog: false);
                }

                subscription.Delivered(next.Cursor, now, _options.Lease);
                await db.SaveChangesAsync(cancellationToken);
                delivered++;
            }

            subscription.StillWorking(clock.GetUtcNow(), _options.Lease);
            await db.SaveChangesAsync(cancellationToken);
        }

        subscription.Release();
        await db.SaveChangesAsync(cancellationToken);
        return new DispatchResult(delivered, [], Backlog: read >= _options.MaxEventsPerTurn);
    }

    /// <summary>One request. Anything but a 2xx answer inside the time limit is a failure.</summary>
    private async Task<(int? StatusCode, string? Error, TimeSpan Took)> SendAsync(WebhookSubscription subscription, StoredEvent sent, CancellationToken cancellationToken)
    {
        // The body is the event exactly as the feed gives it, so one piece of code can read both.
        using var payload = JsonDocument.Parse(sent.Payload);
        var body = JsonSerializer.Serialize(new EventResponse(sent.Cursor.ToString(), sent.Type, sent.OccurredAt, payload.RootElement), _json);
        using var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        request.Headers.Add(WebhookSignature.Header, WebhookSignature.Sign(subscription.Secret, clock.GetUtcNow(), body));
        request.Headers.Add(EventHeader, sent.Type);
        request.Headers.Add(DeliveryHeader, sent.Cursor.ToString());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            return (status, response.IsSuccessStatusCode ? null : $"The receiver answered {status}.", System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"The receiver did not answer within {_options.Timeout.TotalSeconds:0.#} seconds.", System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
        catch (HttpRequestException exception)
        {
            return (null, $"The request could not be made: {exception.Message.TrimEnd('.')}.", System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
    }
}
