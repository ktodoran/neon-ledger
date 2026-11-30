using System.Net;
using NeonLedger.Api;
using NeonLedger.Tests.Infrastructure;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>More than one worker, a worker that dies, and a worker that is stopped.</summary>
public sealed class WebhookConcurrencyTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Workers_that_overlap_deliver_each_event_once_and_in_order()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app, settings: ("Webhooks:MaxEventsPerTurn", "7"));
        host.Receiver.Respond = async _ =>
        {
            await Task.Delay(Random.Shared.Next(0, 4), Ct);
            return HttpStatusCode.OK;
        };
        var second = host.NewReceiver();
        await host.SubscribeAsync();
        await host.SubscribeAsync(url: second.Url);
        var posted = await PostAsync(pair, 60);
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));

        // Short turns, so the subscriptions change hands between workers many times.
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(
            async () =>
            {
                while (host.Receiver.Deliveries.Count < posted.Count || second.Deliveries.Count < posted.Count)
                {
                    await host.DeliverAsync();
                }
            },
            Ct)));

        Assert.Equal(posted, host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
        Assert.Equal(posted, second.Deliveries.Select(d => IdOf(d.Event)));
    }

    [Fact]
    public async Task A_worker_that_stalls_loses_its_lease_and_cannot_move_the_subscription_back()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var posted = await PostAsync(pair, 3);
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        var stalled = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        host.Receiver.Respond = _ =>
        {
            var mine = first;
            first = false;
            return mine ? stalled.Task : Task.FromResult(HttpStatusCode.OK);
        };

        // The first worker sends event 1 and hears nothing back.
        var stuck = Task.Run(() => host.DeliverAsync(), Ct);
        await WaitForAsync(() => host.Receiver.Deliveries.Count == 1);

        // While its lease lasts, nobody else touches the subscription.
        host.Clock.Advance(TimeSpan.FromSeconds(59));
        await host.DeliverAsync();
        Assert.Single(host.Receiver.Deliveries);

        // Once it has run out, another worker starts again from the saved cursor.
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        await host.DeliverAsync();
        Assert.Equal([posted[0], posted[0], posted[1], posted[2]], host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
        var caughtUp = await host.GetAsync(subscription.Id);

        // The first worker's answer arrives at last. It no longer holds the lease, so what
        // it would have saved, an older cursor, is refused.
        stalled.SetResult(HttpStatusCode.OK);
        await stuck;

        var after = await host.GetAsync(subscription.Id);
        Assert.Equal(caughtUp.Cursor, after.Cursor);
        Assert.Equal(host.Receiver.Deliveries[^1].DeliveryId, after.Cursor.ToString());
        Assert.Equal(4, host.Receiver.Deliveries.Count);

        // The repeat carried the same delivery id, which is how a receiver knows to drop it.
        Assert.Equal(host.Receiver.Deliveries[0].DeliveryId, host.Receiver.Deliveries[1].DeliveryId);
        Assert.Equal(3, (await host.AttemptsAsync(subscription.Id)).Count);
    }

    [Fact]
    public async Task A_worker_stopped_in_the_middle_of_a_request_hands_the_subscription_back()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var posted = await PostAsync(pair, 2);
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        var never = new TaskCompletionSource<HttpStatusCode>();
        host.Receiver.Respond = _ => never.Task;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var pass = Task.Run(() => host.DeliverAsync(stopping.Token), Ct);
        await WaitForAsync(() => host.Receiver.Deliveries.Count == 1);
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        var handedBack = await host.GetAsync(subscription.Id);
        Assert.Null(handedBack.LeaseUntil);
        Assert.Equal(subscription.Cursor, handedBack.Cursor);
        Assert.Equal(0, handedBack.ConsecutiveFailures);

        // No waiting for a lease to run out: the next worker carries on at once.
        host.Receiver.Respond = _ => Task.FromResult(HttpStatusCode.OK);
        await host.DeliverAsync();
        Assert.Equal([posted[0], posted[0], posted[1]], host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pausing_or_removing_a_subscription_cuts_off_a_worker_in_the_middle_of_its_turn(bool remove)
    {
        var pair = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var posted = await PostAsync(pair, 3);
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        host.Receiver.Respond = async _ =>
        {
            // The change lands while the first request is on its way.
            await host.ChangeAsync(subscription.Id, (s, _) =>
            {
                if (remove)
                {
                    s.Remove();
                }
                else
                {
                    s.Pause();
                }
            });
            return HttpStatusCode.OK;
        };

        await host.DeliverAsync();

        Assert.Equal(posted[0], IdOf(Assert.Single(host.Receiver.Deliveries).Event));
        var stopped = await host.GetAsync(subscription.Id);
        Assert.Equal(remove ? Webhooks.WebhookStatus.Removed : Webhooks.WebhookStatus.Paused, stopped.Status);
        Assert.Equal(subscription.Cursor, stopped.Cursor);
        if (!remove)
        {
            // The request that was cut off was not recorded, so resuming sends that event again.
            host.Receiver.Respond = _ => Task.FromResult(HttpStatusCode.OK);
            await host.ChangeAsync(subscription.Id, (s, now) => s.Resume(now));
            await host.DeliverAsync();
            Assert.Equal([posted[0], posted[0], posted[1], posted[2]], host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
        }
    }

    private async Task<List<Guid>> PostAsync((AccountResponse Payer, AccountResponse Payee) pair, int count)
    {
        var (payer, payee) = pair;
        var posted = new List<Guid>();
        for (var i = 1; i <= count; i++)
        {
            posted.Add((await app.PostOkAsync($"Event {i}", Debit(payer, i), Credit(payee, i))).Id);
        }

        return posted;
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (!done())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(10, Ct);
        }
    }

    private static Guid IdOf(EventResponse e) => e.Data.GetProperty("id").GetGuid();
}
