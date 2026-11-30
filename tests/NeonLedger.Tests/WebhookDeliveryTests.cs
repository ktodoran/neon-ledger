using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NeonLedger.Api;
using NeonLedger.Events;
using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using NeonLedger.Webhooks;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>
/// What a subscriber is sent, and what happens when it cannot be reached. The receiver is
/// a stand-in for the network and the clock is moved by hand; <see cref="WebhookTransportTests"/>
/// covers the real request.
/// </summary>
public sealed class WebhookDeliveryTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_subscriber_is_sent_each_event_once_in_feed_order_as_the_feed_shows_it()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var posted = new List<Guid>();
        for (var i = 1; i <= 5; i++)
        {
            posted.Add((await app.PostOkAsync($"Payment {i}", Debit(payer, i), Credit(payee, i))).Id);
        }

        await host.DeliverUntilAsync(() => host.Receiver.Deliveries.Count >= 5);

        var feed = (await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]))).Where(e => posted.Contains(IdOf(e))).ToList();
        var deliveries = host.Receiver.Deliveries;
        Assert.Equal(posted, deliveries.Select(d => IdOf(d.Event)));
        Assert.Equal(feed.Select(e => e.Cursor), deliveries.Select(d => d.DeliveryId));
        Assert.All(deliveries, d => Assert.Equal("transaction.posted", d.EventType));

        // The body parses to the item the feed returns, so one piece of code can read both.
        Assert.Equal(JsonSerializer.Serialize(feed[0], Json), JsonSerializer.Serialize(deliveries[0].Event, Json));
        Assert.Equal(feed[0].Cursor, deliveries[0].Event.Cursor);

        var after = await host.GetAsync(subscription.Id);
        Assert.Equal(deliveries[^1].DeliveryId, after.Cursor.ToString());
        Assert.Null(after.LeaseUntil);
        Assert.All(await host.AttemptsAsync(subscription.Id), attempt => Assert.True(attempt.Succeeded));
    }

    [Fact]
    public async Task Each_delivery_is_signed_with_the_subscriptions_secret_over_the_time_and_the_body()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        await app.PostOkAsync("Signed", Debit(payer, 1), Credit(payee, 1));

        await host.DeliverUntilAsync(() => host.Receiver.Deliveries.Count >= 1);

        // Worked out here the way a receiver would, not with the ledger's own signing code.
        var delivery = host.Receiver.Deliveries[0];
        var parts = delivery.Signature.Split(',').Select(part => part.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(subscription.Secret), Encoding.UTF8.GetBytes($"{parts["t"]}.{delivery.Body}"));
        Assert.Equal(Convert.ToHexStringLower(expected), parts["v1"]);
        Assert.Equal(host.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), parts["t"]);
        Assert.StartsWith("whsec_", subscription.Secret, StringComparison.Ordinal);
        Assert.Equal(70, subscription.Secret.Length);
    }

    [Fact]
    public async Task An_event_that_fails_holds_the_ones_behind_it_and_is_the_first_thing_tried_again()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var down = true;
        host.Receiver.Respond = _ => Task.FromResult(down ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var posted = new List<Guid>();
        for (var i = 1; i <= 3; i++)
        {
            posted.Add((await app.PostOkAsync($"Held {i}", Debit(payer, i), Credit(payee, i))).Id);
        }

        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        var failed = await host.DeliverAsync();

        // One request, for the first event. The other two were not tried.
        var failure = Assert.Single(failed.Failures, f => f.SubscriptionId == subscription.Id);
        Assert.Equal("The receiver answered 503.", failure.Error);
        Assert.Equal(posted[0], IdOf(Assert.Single(host.Receiver.Deliveries).Event));
        var held = await host.GetAsync(subscription.Id);
        Assert.Equal(subscription.Cursor, held.Cursor);
        Assert.Equal(1, held.ConsecutiveFailures);
        Assert.Equal(host.Clock.GetUtcNow() + TimeSpan.FromSeconds(10), held.NextAttemptAt, TimeSpan.FromMilliseconds(1));
        Assert.Null(held.LeaseUntil);

        // Not before its time, even though the receiver is back.
        down = false;
        host.Clock.Advance(TimeSpan.FromSeconds(9));
        await host.DeliverAsync();
        Assert.Single(host.Receiver.Deliveries);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.DeliverAsync();

        Assert.Equal([posted[0], posted[0], posted[1], posted[2]], host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
        var recovered = await host.GetAsync(subscription.Id);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.LastError);
        var attempts = await host.AttemptsAsync(subscription.Id);
        Assert.Equal([false, true, true, true], attempts.Select(a => a.Succeeded));
        Assert.Equal(503, attempts[0].StatusCode);
    }

    [Fact]
    public async Task Failures_in_a_row_wait_longer_each_time_then_pause_the_subscription_until_it_is_resumed()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app, settings: ("Webhooks:PauseAfterFailures", "4"));
        var subscription = await host.SubscribeAsync();
        host.Receiver.Respond = _ => Task.FromResult(HttpStatusCode.InternalServerError);
        var posted = await app.PostOkAsync("Never accepted", Debit(payer, 1), Credit(payee, 1));
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted.Id));

        var waits = new List<TimeSpan>();
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await host.DeliverAsync();
            Assert.Equal(attempt, host.Receiver.Deliveries.Count);
            var state = await host.GetAsync(subscription.Id);
            waits.Add(state.NextAttemptAt - host.Clock.GetUtcNow());
            host.Clock.Advance(state.NextAttemptAt - host.Clock.GetUtcNow());
        }

        Assert.Equal(
            [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)],
            waits.Select(wait => TimeSpan.FromSeconds(Math.Round(wait.TotalSeconds))));
        var paused = await host.GetAsync(subscription.Id);
        Assert.Equal(WebhookStatus.Paused, paused.Status);
        Assert.Equal(subscription.Cursor, paused.Cursor);

        // Paused means left alone, however much time passes.
        host.Clock.Advance(TimeSpan.FromDays(2));
        await host.DeliverAsync();
        Assert.Equal(4, host.Receiver.Deliveries.Count);

        host.Receiver.Respond = _ => Task.FromResult(HttpStatusCode.OK);
        await host.ChangeAsync(subscription.Id, (s, now) => s.Resume(now));
        await host.DeliverAsync();

        Assert.Equal(5, host.Receiver.Deliveries.Count);
        Assert.All(host.Receiver.Deliveries, d => Assert.Equal(posted.Id, IdOf(d.Event)));
        var resumed = await host.GetAsync(subscription.Id);
        Assert.Equal(WebhookStatus.Active, resumed.Status);
        Assert.Equal(0, resumed.ConsecutiveFailures);
    }

    [Fact]
    public void The_wait_after_a_failure_grows_to_an_hour_and_stays_there()
    {
        var now = DateTimeOffset.UnixEpoch;
        var subscription = WebhookSubscription.Create("https://example.com/hooks", null, null, EventCursor.Start, now);

        var waits = new List<double>();
        for (var i = 0; i < 8; i++)
        {
            subscription.Failed("down", now, pauseAfter: 100);
            waits.Add((subscription.NextAttemptAt - now).TotalSeconds);
        }

        Assert.Equal([10, 30, 120, 600, 1800, 3600, 3600, 3600], waits);
    }

    [Fact]
    public async Task One_subscriber_being_down_does_not_delay_another()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var healthy = host.Receiver;
        var broken = host.NewReceiver();
        broken.Respond = _ => Task.FromResult(HttpStatusCode.BadGateway);
        var failing = await host.SubscribeAsync(url: broken.Url);
        var up = await host.SubscribeAsync();
        var posted = new List<Guid>();
        for (var i = 1; i <= 3; i++)
        {
            posted.Add((await app.PostOkAsync($"Independent {i}", Debit(payer, i), Credit(payee, i))).Id);
        }

        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        var pass = await host.DeliverAsync();

        Assert.Equal(failing.Id, Assert.Single(pass.Failures).SubscriptionId);
        Assert.Single(broken.Deliveries);
        Assert.Equal(posted, healthy.Deliveries.Select(d => IdOf(d.Event)));
        Assert.Equal(0, (await host.GetAsync(up.Id)).ConsecutiveFailures);
        Assert.Equal(1, (await host.GetAsync(failing.Id)).ConsecutiveFailures);
    }

    [Fact]
    public async Task A_subscription_for_some_event_types_is_sent_only_those_and_moves_past_the_rest()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync([EventTypes.PaymentCreated, EventTypes.PaymentCanceled]);
        await app.PostOkAsync("Not wanted", Debit(payer, 1), Credit(payee, 1));
        var payment = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        await app.CancelAsync(NewKey(), payment.Id);
        var last = await app.PostOkAsync("Not wanted either", Debit(payer, 1), Credit(payee, 1));

        var feed = await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == last.Id));
        await host.DeliverUntilAsync(() => host.GetAsync(subscription.Id).GetAwaiter().GetResult().Cursor.ToString() == feed[^1].Cursor);

        Assert.Equal(["payment.created", "payment.canceled"], host.Receiver.Deliveries.Select(d => d.EventType));
        Assert.All(host.Receiver.Deliveries, d => Assert.Equal(payment.Id, IdOf(d.Event)));
    }

    [Fact]
    public async Task A_subscription_for_one_caller_is_sent_that_callers_events_and_is_not_stirred_by_anyone_elses()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        var other = await app.NewCallerAsync($"webhook-other-{Guid.NewGuid():N}");
        var (theirPayer, theirPayee) = await other.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var everyones = host.Receiver;
        var theirs = host.NewReceiver();
        await host.SubscribeAsync();
        var scoped = await host.SubscribeAsync(url: theirs.Url, callerId: other.CallerId);
        var posted = new List<(Guid Id, bool Theirs)>();
        for (var i = 1; i <= 3; i++)
        {
            posted.Add(((await app.PostOkAsync($"Ours {i}", Debit(payer, i), Credit(payee, i))).Id, false));
            posted.Add(((await other.PostOkAsync($"Theirs {i}", Debit(theirPayer, i), Credit(theirPayee, i))).Id, true));
        }

        await host.DeliverUntilAsync(() => everyones.Deliveries.Count >= 6 && theirs.Deliveries.Count >= 3);

        Assert.Equal(posted.Select(p => p.Id), everyones.Deliveries.Select(d => IdOf(d.Event)));
        Assert.Equal(posted.Where(p => p.Theirs).Select(p => p.Id), theirs.Deliveries.Select(d => IdOf(d.Event)));

        // An event that is not this caller's gives the worker nothing to do for the subscription.
        var caughtUp = await host.GetAsync(scoped.Id);
        var ours = await app.PostOkAsync("Ours again", Debit(payer, 1), Credit(payee, 1));
        await host.DeliverUntilAsync(() => everyones.Deliveries.Any(d => IdOf(d.Event) == ours.Id));

        Assert.Equal(3, theirs.Deliveries.Count);
        Assert.Equal(caughtUp.LeaseId, (await host.GetAsync(scoped.Id)).LeaseId);
    }

    [Fact]
    public async Task A_new_subscription_starts_from_now_unless_it_asks_for_everything()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        var before = await app.PostOkAsync("Before subscribing", Debit(payer, 1), Credit(payee, 1));

        // Readable in the feed, so it is behind any cursor taken from here on.
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == before.Id));
        await using var host = new WebhookHost(app);
        var fromNow = host.Receiver;
        var fromStart = host.NewReceiver();
        await host.SubscribeAsync();
        await host.SubscribeAsync(fromStart: true, url: fromStart.Url);
        var after = await app.PostOkAsync("After subscribing", Debit(payer, 1), Credit(payee, 1));

        await host.DeliverUntilAsync(() => fromNow.Deliveries.Any(d => IdOf(d.Event) == after.Id) && fromStart.Deliveries.Any(d => IdOf(d.Event) == after.Id));

        Assert.Equal(after.Id, IdOf(Assert.Single(fromNow.Deliveries).Event));

        // Everything means every caller's, so it is compared with the whole feed and not
        // with this caller's reading of it: other tests in the class bring other callers.
        Assert.Equal(await host.WholeFeedAsync(), fromStart.Deliveries.Select(d => d.DeliveryId));
        Assert.Contains(fromStart.Deliveries, d => IdOf(d.Event) == before.Id);
    }

    [Fact]
    public async Task A_long_backlog_is_delivered_a_turn_at_a_time_and_the_pass_says_there_is_more()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app, settings: ("Webhooks:MaxEventsPerTurn", "4"));
        var subscription = await host.SubscribeAsync();
        var posted = new List<Guid>();
        for (var i = 1; i <= 10; i++)
        {
            posted.Add((await app.PostOkAsync($"Backlog {i}", Debit(payer, i), Credit(payee, i))).Id);
        }

        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == posted[^1]));
        var first = await host.DeliverAsync();
        var second = await host.DeliverAsync();
        var third = await host.DeliverAsync();

        Assert.True(first.Backlog);
        Assert.True(second.Backlog);
        Assert.False(third.Backlog);
        Assert.Equal(posted, host.Receiver.Deliveries.Select(d => IdOf(d.Event)));
        Assert.Null((await host.GetAsync(subscription.Id)).LeaseUntil);
    }

    [Fact]
    public async Task A_pass_with_nothing_to_send_writes_nothing()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var posted = await app.PostOkAsync("Only one", Debit(payer, 1), Credit(payee, 1));
        await host.DeliverUntilAsync(() => host.Receiver.Deliveries.Any(d => IdOf(d.Event) == posted.Id));
        var caughtUp = await host.GetAsync(subscription.Id);

        var idle = await host.DeliverAsync();

        // A claim would have changed the lease id.
        Assert.Equal(0, idle.Delivered);
        Assert.Equal(caughtUp.LeaseId, (await host.GetAsync(subscription.Id)).LeaseId);
    }

    [Fact]
    public async Task A_paused_subscription_keeps_its_place_and_a_removed_one_is_never_sent_to_again()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        await host.ChangeAsync(subscription.Id, (s, _) => s.Pause());
        var whilePaused = await app.PostOkAsync("While paused", Debit(payer, 1), Credit(payee, 1));
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == whilePaused.Id));

        await host.DeliverAsync();
        Assert.Empty(host.Receiver.Deliveries);

        await host.ChangeAsync(subscription.Id, (s, now) => s.Resume(now));
        await host.DeliverAsync();
        Assert.Equal(whilePaused.Id, IdOf(Assert.Single(host.Receiver.Deliveries).Event));

        await host.ChangeAsync(subscription.Id, (s, _) => s.Remove());
        var afterRemoval = await app.PostOkAsync("After removal", Debit(payer, 1), Credit(payee, 1));
        await app.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == afterRemoval.Id));
        await host.DeliverAsync();

        Assert.Single(host.Receiver.Deliveries);
        Assert.Empty((await host.GetAsync(subscription.Id)).Secret);
    }

    private static Guid IdOf(EventResponse e) => e.Data.GetProperty("id").GetGuid();
}
