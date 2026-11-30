using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Events;
using NeonLedger.Webhooks;

namespace NeonLedger.Tests.Infrastructure;

/// <summary>A clock that moves only when a test moves it.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>One request the ledger made to a receiver.</summary>
public sealed record Delivery(string Signature, string EventType, string DeliveryId, string Body)
{
    public EventResponse Event => JsonSerializer.Deserialize<EventResponse>(Body, LedgerApp.Json)!;
}

/// <summary>An address events can be sent to, what arrived there, and how it answers.</summary>
public sealed class Receiver
{
    private readonly ConcurrentQueue<Delivery> _deliveries = new();

    public string Url { get; } = $"https://receiver.test/{Guid.NewGuid():N}";

    /// <summary>Decides the answer to each delivery. Accepts everything until a test says otherwise.</summary>
    public Func<Delivery, Task<HttpStatusCode>> Respond { get; set; } = _ => Task.FromResult(HttpStatusCode.OK);

    public IReadOnlyList<Delivery> Deliveries => [.. _deliveries];

    public Task<HttpStatusCode> ReceiveAsync(Delivery delivery)
    {
        _deliveries.Enqueue(delivery);
        return Respond(delivery);
    }
}

/// <summary>
/// Stands where the network would be, and routes each request to the <see cref="Receiver"/>
/// at its address. A request for any other address belongs to a subscription another test
/// in the class left behind; it is accepted and forgotten.
/// </summary>
public sealed class Network : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Receiver> _receivers = new();

    public Receiver NewReceiver()
    {
        var receiver = new Receiver();
        _receivers[receiver.Url] = receiver;
        return receiver;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!_receivers.TryGetValue(request.RequestUri!.AbsoluteUri, out var receiver))
        {
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        var delivery = new Delivery(
            request.Headers.GetValues(WebhookSignature.Header).Single(),
            request.Headers.GetValues(WebhookDispatcher.EventHeader).Single(),
            request.Headers.GetValues(WebhookDispatcher.DeliveryHeader).Single(),
            await request.Content!.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(await receiver.ReceiveAsync(delivery).WaitAsync(cancellationToken));
    }
}

/// <summary>
/// The ledger as the delivery worker runs it, on a test's database, with a clock the test
/// moves and, unless the test wants real requests, a <see cref="Network"/> in place of the
/// real one.
/// </summary>
public sealed class WebhookHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly Network _network = new();
    private readonly List<string> _urls = [];

    public WebhookHost(LedgerApp app, bool realNetwork = false, params (string Key, string Value)[] settings)
    {
        Receiver = _network.NewReceiver();
        _factory = app.With(
            services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                if (!realNetwork)
                {
                    services.AddHttpClient(WebhookDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _network);
                }
            },
            settings);
    }

    /// <summary>The receiver <see cref="SubscribeAsync"/> subscribes unless told otherwise.</summary>
    public Receiver Receiver { get; }

    public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

    public Receiver NewReceiver() => _network.NewReceiver();

    public IServiceProvider Services => _factory.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<WebhookSubscription> SubscribeAsync(string[]? eventTypes = null, bool fromStart = false, string? url = null, Guid? callerId = null)
    {
        url ??= Receiver.Url;
        _urls.Add(url);
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookRegistry>().AddAsync(url, eventTypes, callerId, fromStart, Ct);
    }

    /// <summary>Runs a command the way the program does, with its output captured.</summary>
    public async Task<(int ExitCode, string Output)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        var exitCode = await AdminCommands.RunAsync(args, _factory.Services, output, Ct);
        return (exitCode, output.ToString());
    }

    /// <summary>One pass, as one turn of the worker's loop makes it.</summary>
    public async Task<DispatchResult> DeliverAsync(CancellationToken? cancellationToken = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookDispatcher>().DeliverDueAsync(cancellationToken ?? Ct);
    }

    /// <summary>
    /// Passes until <paramref name="done"/>. The feed holds an event back while an older
    /// transaction is open anywhere on the server, so one pass may be too early to see it.
    /// </summary>
    public async Task DeliverUntilAsync(Func<bool> done)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            await DeliverAsync();
            if (done())
            {
                return;
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, "The expected deliveries were not made.");
            await Task.Delay(25, Ct);
        }
    }

    /// <summary>
    /// The cursors of every readable event, whoever it belongs to. A caller's own feed is
    /// only part of this once another caller has used the same database.
    /// </summary>
    public async Task<List<string>> WholeFeedAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var events = await scope.ServiceProvider.GetRequiredService<EventLog>().ReadAsync(EventCursor.Start, 100_000, ownerId: null, Ct);
        return [.. events.Select(e => e.Cursor.ToString())];
    }

    public async Task<WebhookSubscription> GetAsync(Guid id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().WebhookSubscriptions.AsNoTracking().SingleAsync(s => s.Id == id, Ct);
    }

    public async Task<List<WebhookAttempt>> AttemptsAsync(Guid id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var attempts = await scope.ServiceProvider.GetRequiredService<WebhookRegistry>().RecentAttemptsAsync(id, 1000, Ct);
        attempts.Reverse();
        return attempts;
    }

    public async Task ChangeAsync(Guid id, Action<WebhookSubscription, DateTimeOffset> change)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<WebhookRegistry>().ChangeAsync(id, change, Ct));
    }

    /// <summary>Removes what the test subscribed, so the next test's passes have less to walk past.</summary>
    public async ValueTask DisposeAsync()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
            await db.WebhookSubscriptions
                .Where(s => _urls.Contains(s.Url))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, WebhookStatus.Removed), CancellationToken.None);
        }

        await _factory.DisposeAsync();
    }
}
