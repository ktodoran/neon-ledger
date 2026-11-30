using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NeonLedger.Api;
using NeonLedger.Tests.Infrastructure;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>Deliveries over a real socket, to a real listener on this machine.</summary>
public sealed class WebhookTransportTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_delivery_is_a_signed_json_post_that_a_receiver_can_check()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        var requests = new ConcurrentQueue<(string Method, string? ContentType, string? UserAgent, string Signature, string Body)>();
        await using var listener = await ListenAsync(async context =>
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            requests.Enqueue((
                context.Request.Method,
                context.Request.ContentType,
                context.Request.Headers.UserAgent,
                context.Request.Headers["Neon-Ledger-Signature"].ToString(),
                await reader.ReadToEndAsync(context.RequestAborted)));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        await using var host = new WebhookHost(app, realNetwork: true);
        var subscription = await host.SubscribeAsync(url: $"{listener.Urls.Single()}/hooks");
        var posted = await PostAsync(pair, "Over the wire");

        await host.DeliverUntilAsync(() => !requests.IsEmpty);

        var request = Assert.Single(requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal("NeonLedger-Webhooks/1", request.UserAgent);
        var signature = request.Signature.Split(',').Select(part => part.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(subscription.Secret), Encoding.UTF8.GetBytes($"{signature["t"]}.{request.Body}"));
        Assert.Equal(Convert.ToHexStringLower(expected), signature["v1"]);
        Assert.Contains(posted.Id.ToString(), request.Body);
        var attempt = Assert.Single(await host.AttemptsAsync(subscription.Id));
        Assert.Equal(204, attempt.StatusCode);
        Assert.True(attempt.Succeeded);
    }

    [Fact]
    public async Task A_redirect_is_a_failure_and_is_not_followed()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        var paths = new ConcurrentQueue<string>();
        await using var listener = await ListenAsync(context =>
        {
            paths.Enqueue(context.Request.Path);
            context.Response.Redirect("/elsewhere");
            return Task.CompletedTask;
        });
        await using var host = new WebhookHost(app, realNetwork: true);
        var subscription = await host.SubscribeAsync(url: $"{listener.Urls.Single()}/hooks");
        await PostAsync(pair, "Redirected");

        await host.DeliverUntilAsync(() => !paths.IsEmpty);

        Assert.Equal(["/hooks"], paths);
        var attempt = Assert.Single(await host.AttemptsAsync(subscription.Id));
        Assert.Equal("The receiver answered 302.", attempt.Error);
        Assert.Equal(1, (await host.GetAsync(subscription.Id)).ConsecutiveFailures);
    }

    [Fact]
    public async Task A_receiver_that_takes_too_long_is_a_failure()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        var received = 0;
        await using var listener = await ListenAsync(async context =>
        {
            Interlocked.Increment(ref received);
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
        });
        await using var host = new WebhookHost(app, realNetwork: true, ("Webhooks:Timeout", "00:00:00.300"));
        var subscription = await host.SubscribeAsync(url: $"{listener.Urls.Single()}/hooks");
        await PostAsync(pair, "Too slow");

        await host.DeliverUntilAsync(() => Volatile.Read(ref received) > 0);

        var attempt = Assert.Single(await host.AttemptsAsync(subscription.Id));
        Assert.Null(attempt.StatusCode);
        Assert.Equal("The receiver did not answer within 0.3 seconds.", attempt.Error);
        Assert.InRange(attempt.DurationMs, 250, 5_000);
    }

    [Fact]
    public async Task Nothing_listening_is_a_failure()
    {
        var pair = await app.CreatePairBehindFeedAsync();
        // Open a listener to be given a free port, then close it so nothing is there.
        string url;
        await using (var listener = await ListenAsync(_ => Task.CompletedTask))
        {
            url = $"{listener.Urls.Single()}/hooks";
        }

        await using var host = new WebhookHost(app, realNetwork: true);
        var subscription = await host.SubscribeAsync(url: url);
        await PostAsync(pair, "Nobody home");

        await host.DeliverUntilAsync(() => host.AttemptsAsync(subscription.Id).GetAwaiter().GetResult().Count > 0);

        var attempt = Assert.Single(await host.AttemptsAsync(subscription.Id));
        Assert.Null(attempt.StatusCode);
        Assert.StartsWith("The request could not be made:", attempt.Error, StringComparison.Ordinal);
    }

    private Task<TransactionResponse> PostAsync((AccountResponse Payer, AccountResponse Payee) pair, string description) =>
        app.PostOkAsync(description, Debit(pair.Payer, 1), Credit(pair.Payee, 1));

    private static async Task<WebApplication> ListenAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var listener = builder.Build();
        listener.Run(handler);
        await listener.StartAsync(Ct);
        return listener;
    }
}
