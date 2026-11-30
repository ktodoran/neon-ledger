using System.Net;
using NeonLedger.Events;
using NeonLedger.Tests.Infrastructure;
using NeonLedger.Webhooks;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>The <c>webhooks</c> command, run the way the program runs it, with its output captured.</summary>
public sealed class WebhookCommandTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Adding_a_subscription_prints_its_secret_once_and_the_list_never_does()
    {
        await using var host = new WebhookHost(app);

        var (exitCode, output) = await host.RunAsync("webhooks", "add", "https://example.com/hooks");

        var secret = Assert.Single(output.Split('\n', StringSplitOptions.TrimEntries), line => line.StartsWith("whsec_", StringComparison.Ordinal));
        Assert.Equal(0, exitCode);
        Assert.Contains("every event to https://example.com/hooks, from now on", output);
        Assert.Contains("only time it is shown", output);
        var (_, listed) = await host.RunAsync("webhooks", "list");
        var line = Assert.Single(listed.Split('\n'), line => line.Contains("https://example.com/hooks", StringComparison.Ordinal));
        Assert.Contains("active", line);
        Assert.Contains("(all events)  caught up", line);
        Assert.DoesNotContain(secret, listed);
        await RemoveAsync(host, line);
    }

    [Fact]
    public async Task A_quiet_add_prints_only_the_secret_so_a_script_can_capture_it()
    {
        await using var host = new WebhookHost(app);

        var (exitCode, output) = await host.RunAsync("webhooks", "add", "http://localhost:4000/hooks", "--events", "payment.settled,payment.returned", "--from-start", "--quiet");

        Assert.Equal(0, exitCode);
        Assert.Matches("^whsec_[0-9a-f]{64}$", output.Trim());
        var (_, listed) = await host.RunAsync("webhooks", "list");
        var line = Assert.Single(listed.Split('\n'), line => line.Contains("http://localhost:4000/hooks", StringComparison.Ordinal));
        Assert.Contains("(payment.settled,payment.returned)", line);
        Assert.Equal(EventCursor.Start, (await host.GetAsync(Guid.Parse(line.Split(' ')[0]))).Cursor);
        await RemoveAsync(host, line);
    }

    [Fact]
    public async Task A_subscription_can_be_limited_to_one_callers_events_by_name()
    {
        await using var host = new WebhookHost(app);

        var (exitCode, output) = await host.RunAsync("webhooks", "add", "https://example.com/only-tests", "--caller", "tests", "--events", "payment.settled");

        Assert.Equal(0, exitCode);
        Assert.Contains("payment.settled of tests to https://example.com/only-tests", output);
        var (_, listed) = await host.RunAsync("webhooks", "list");
        var line = Assert.Single(listed.Split('\n'), line => line.Contains("https://example.com/only-tests", StringComparison.Ordinal));
        Assert.Contains("(payment.settled of tests)", line);
        Assert.Equal(app.CallerId, (await host.GetAsync(Guid.Parse(line.Split(' ')[0]))).CallerId);
        await RemoveAsync(host, line);
    }

    [Theory]
    [InlineData("webhooks")]
    [InlineData("webhooks", "add")]
    [InlineData("webhooks", "add", "not a url")]
    [InlineData("webhooks", "add", "/hooks")]
    [InlineData("webhooks", "add", "http://example.com/hooks")]
    [InlineData("webhooks", "add", "ftp://example.com/hooks")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--events")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--events", "payment.exploded")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--events", ",")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--loudly")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--caller")]
    [InlineData("webhooks", "add", "https://example.com/hooks", "--caller", "nobody-by-this-name")]
    [InlineData("webhooks", "pause")]
    [InlineData("webhooks", "pause", "not-an-id")]
    [InlineData("webhooks", "resume", "00000000-0000-0000-0000-000000000000")]
    [InlineData("webhooks", "remove", "00000000-0000-0000-0000-000000000000")]
    [InlineData("webhooks", "deliver", "--forever")]
    public async Task A_command_that_makes_no_sense_changes_nothing_and_fails(params string[] args)
    {
        await using var host = new WebhookHost(app);
        var (_, before) = await host.RunAsync("webhooks", "list");

        var (exitCode, _) = await host.RunAsync(args);

        var (_, after) = await host.RunAsync("webhooks", "list");
        Assert.Equal(2, exitCode);
        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData("https://example.com/hooks", true)]
    [InlineData("https://hooks.example.com:8443/ledger?source=neon", true)]
    [InlineData("http://localhost:4000/hooks", true)]
    [InlineData("http://127.0.0.1:4000/hooks", true)]
    [InlineData("http://[::1]:4000/hooks", true)]
    [InlineData("http://example.com/hooks", false)]
    [InlineData("http://localhost.example.com/hooks", false)]
    [InlineData("http://192.168.1.10/hooks", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("example.com/hooks", false)]
    [InlineData("", false)]
    public void A_webhook_url_is_https_or_plain_http_to_this_machine(string url, bool accepted) =>
        Assert.Equal(accepted, WebhookRegistry.WhyNot(url) is null);

    [Fact]
    public void The_signature_is_hmac_sha256_of_the_time_a_dot_and_the_body()
    {
        // The expected value is from: printf '1700000000.{"a":1}' | openssl dgst -sha256 -hmac whsec_test
        var header = WebhookSignature.Sign("whsec_test", DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), """{"a":1}""");

        Assert.Equal("t=1700000000,v1=38877139021993b830af32feea6e18a8da83eb2f6e49ee50bd9e4cf4ca4d3789", header);
    }

    [Fact]
    public async Task Pausing_resuming_and_removing_a_subscription_show_in_the_list()
    {
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var id = subscription.Id.ToString();

        var (paused, pausedOutput) = await host.RunAsync("webhooks", "pause", id);
        var (_, whilePaused) = await host.RunAsync("webhooks", "list");
        var (resumed, _) = await host.RunAsync("webhooks", "resume", id);
        var (_, whileActive) = await host.RunAsync("webhooks", "list");
        var (removed, _) = await host.RunAsync("webhooks", "remove", id);
        var (_, afterRemoval) = await host.RunAsync("webhooks", "list");
        var (again, _) = await host.RunAsync("webhooks", "remove", id);

        Assert.Equal([0, 0, 0, 2], [paused, resumed, removed, again]);
        Assert.Contains($"Subscription {id} is paused.", pausedOutput);
        Assert.Contains("paused", Assert.Single(whilePaused.Split('\n'), line => line.StartsWith(id, StringComparison.Ordinal)));
        Assert.Contains("active", Assert.Single(whileActive.Split('\n'), line => line.StartsWith(id, StringComparison.Ordinal)));
        Assert.DoesNotContain(id, afterRemoval);
    }

    [Fact]
    public async Task Delivering_once_sends_what_is_waiting_and_says_whether_it_all_went_through()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app);
        var subscription = await host.SubscribeAsync();
        var id = subscription.Id.ToString();
        var first = await app.PostOkAsync("First", Debit(payer, 1), Credit(payee, 1));
        await app.ReadEventsUntilAsync(all => all.Any(e => e.Data.GetProperty("id").GetGuid() == first.Id));

        var (delivered, deliveredOutput) = await host.RunAsync("webhooks", "deliver", "--once");

        Assert.Equal(0, delivered);
        Assert.Contains("Delivered 1 event(s).", deliveredOutput);
        Assert.Single(host.Receiver.Deliveries);

        host.Receiver.Respond = _ => Task.FromResult(HttpStatusCode.NotFound);
        var second = await app.PostOkAsync("Second", Debit(payer, 1), Credit(payee, 1));
        await app.ReadEventsUntilAsync(all => all.Any(e => e.Data.GetProperty("id").GetGuid() == second.Id));

        var (failed, failedOutput) = await host.RunAsync("webhooks", "deliver", "--once");

        Assert.Equal(1, failed);
        Assert.Contains($"Not delivered to {host.Receiver.Url}: The receiver answered 404. Failure 1 in a row.", failedOutput);
        var (_, listed) = await host.RunAsync("webhooks", "list");
        Assert.Contains("1 event(s) behind", Assert.Single(listed.Split('\n'), line => line.StartsWith(id, StringComparison.Ordinal)));
        Assert.Contains("1 failure(s) in a row. The receiver answered 404. Next attempt at", listed);
        var (_, attempts) = await host.RunAsync("webhooks", "attempts", id);
        var lines = attempts.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("The receiver answered 404.", lines[0]);
        Assert.Contains("delivered (200)", lines[1]);
    }

    [Fact]
    public async Task A_lease_too_short_for_the_timeout_is_refused_before_anything_is_sent()
    {
        await using var host = new WebhookHost(app, settings: [("Webhooks:Lease", "00:00:15"), ("Webhooks:Timeout", "00:00:10")]);

        var refused = await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => host.RunAsync("webhooks", "deliver", "--once"));

        Assert.Contains("Lease must be at least twice Timeout", refused.Message);
    }

    [Fact]
    public async Task The_worker_keeps_delivering_until_it_is_stopped()
    {
        var (payer, payee) = await app.CreatePairBehindFeedAsync();
        await using var host = new WebhookHost(app, settings: ("Webhooks:PollInterval", "00:00:00.020"));
        await host.SubscribeAsync();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var output = new StringWriter();
        var worker = Task.Run(() => AdminCommands.RunAsync(["webhooks", "deliver"], host.Services, TextWriter.Synchronized(output), stopping.Token), Ct);

        // Events posted while it runs arrive without anything prompting it.
        for (var round = 1; round <= 3; round++)
        {
            await app.PostOkAsync($"Round {round}", Debit(payer, 1), Credit(payee, 1));
            await WaitForAsync(() => host.Receiver.Deliveries.Count == round);
        }

        Assert.False(worker.IsCompleted);
        await stopping.CancelAsync();
        Assert.Equal(0, await worker);
        Assert.StartsWith("Delivering webhooks.", output.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("Stopped.", output.ToString().TrimEnd(), StringComparison.Ordinal);
    }

    private static async Task RemoveAsync(WebhookHost host, string listedLine)
    {
        var (exitCode, _) = await host.RunAsync("webhooks", "remove", listedLine.Split(' ')[0]);
        Assert.Equal(0, exitCode);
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
}
