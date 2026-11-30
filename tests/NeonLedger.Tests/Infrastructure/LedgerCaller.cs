using System.Net.Http.Json;
using NeonLedger.Api;
using NeonLedger.Domain;
using NeonLedger.Payments;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests.Infrastructure;

/// <summary>
/// One caller of the ledger: a client that presents its key, and the requests tests make
/// most. <see cref="LedgerApp"/> is the caller named "tests"; <see cref="LedgerApp.NewCallerAsync"/>
/// makes others.
/// </summary>
public class LedgerCaller
{
    public LedgerCaller(HttpClient client, Guid callerId)
    {
        Client = client;
        CallerId = callerId;
    }

    protected LedgerCaller()
    {
    }

    public HttpClient Client { get; protected set; } = null!;

    /// <summary>The caller <see cref="Client"/> is authenticated as.</summary>
    public Guid CallerId { get; protected set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<AccountResponse> CreateAccountAsync(
        string name,
        Direction normalBalance = Direction.Credit,
        bool allowNegative = false,
        string currency = "USD")
    {
        var response = await Client.PostAsJsonAsync(
            "/v1/accounts",
            new CreateAccountRequest(name, currency, normalBalance, allowNegative),
            Json,
            Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(Json, Ct))!;
    }

    /// <summary>A debit-normal account that may go negative: where money enters the ledger from.</summary>
    public Task<AccountResponse> CreateFundingAccountAsync(string currency = "USD") =>
        CreateAccountAsync("Settlement", Direction.Debit, allowNegative: true, currency);

    /// <summary>A customer account holding <paramref name="balance"/>, funded from a new settlement account.</summary>
    public async Task<AccountResponse> CreateFundedAccountAsync(string name, long balance)
    {
        var funding = await CreateFundingAccountAsync();
        var account = await CreateAccountAsync(name);
        var response = await PostAsync(NewKey(), "Opening deposit", Debit(funding, balance), Credit(account, balance));
        response.EnsureSuccessStatusCode();
        return await GetAccountAsync(account.Id);
    }

    /// <summary>
    /// A funded payer and a payee, returned once the feed shows the opening deposit. A webhook
    /// subscription made after this starts after the deposit and is not sent it.
    /// </summary>
    public async Task<(AccountResponse Payer, AccountResponse Payee)> CreatePairBehindFeedAsync(long balance = 1_000_000)
    {
        var payer = await CreateFundedAccountAsync("Payer", balance);
        var payee = await CreateAccountAsync("Payee");
        await ReadEventsUntilAsync(all => all.Any(e =>
            e.Type == "transaction.posted"
            && e.Data.GetProperty("entries").EnumerateArray().Any(entry => entry.GetProperty("accountId").GetGuid() == payer.Id)));
        return (payer, payee);
    }

    public async Task<AccountResponse> GetAccountAsync(Guid id) =>
        (await Client.GetFromJsonAsync<AccountResponse>($"/v1/accounts/{id}", Json, Ct))!;

    public Task<HttpResponseMessage> PostAsync(string? key, string description, params EntryRequest[] entries) =>
        SendAsync("/v1/transactions", key, new PostTransactionRequest(description, entries));

    public Task<HttpResponseMessage> ReverseAsync(string? key, Guid transactionId) =>
        SendAsync($"/v1/transactions/{transactionId}/reversal", key, body: null);

    public Task<HttpResponseMessage> CreatePaymentAsync(
        string? key,
        PaymentRail rail,
        AccountResponse source,
        AccountResponse destination,
        long amount,
        string description = "Payment",
        DateOnly? effectiveDate = null) =>
        SendAsync("/v1/payments", key, new CreatePaymentRequest(rail, source.Id, destination.Id, amount, description, effectiveDate));

    /// <summary>Creates a payment that must be accepted, and returns it.</summary>
    public async Task<PaymentResponse> CreatePaymentOkAsync(
        PaymentRail rail,
        AccountResponse source,
        AccountResponse destination,
        long amount,
        string description = "Payment",
        DateOnly? effectiveDate = null)
    {
        var response = await CreatePaymentAsync(NewKey(), rail, source, destination, amount, description, effectiveDate);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return await ReadAsync<PaymentResponse>(response);
    }

    /// <summary>
    /// Runs settlement and returns what it did. A run settles everything due in the database,
    /// so tests that share one look only at the batches for accounts they opened.
    /// </summary>
    public async Task<SettlementRunResponse> RunSettlementAsync(DateOnly? asOf = null)
    {
        var response = await Client.PostAsJsonAsync("/v1/settlement-runs", new SettlementRunRequest(asOf), Json, Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync<SettlementRunResponse>(response);
    }

    public async Task<TransactionResponse> GetTransactionAsync(Guid id) =>
        (await Client.GetFromJsonAsync<TransactionResponse>($"/v1/transactions/{id}", Json, Ct))!;

    public Task<HttpResponseMessage> SettleAsync(string? key, Guid paymentId) =>
        SendAsync($"/v1/payments/{paymentId}/settle", key, body: null);

    public Task<HttpResponseMessage> CancelAsync(string? key, Guid paymentId) =>
        SendAsync($"/v1/payments/{paymentId}/cancel", key, body: null);

    public Task<HttpResponseMessage> ReturnAsync(string? key, Guid paymentId, string? reason = "R01") =>
        SendAsync($"/v1/payments/{paymentId}/return", key, new ReturnPaymentRequest(reason));

    public async Task<PaymentResponse> GetPaymentAsync(Guid id) =>
        (await Client.GetFromJsonAsync<PaymentResponse>($"/v1/payments/{id}", Json, Ct))!;

    public async Task<TransactionResponse> PostOkAsync(string description, params EntryRequest[] entries)
    {
        var response = await PostAsync(NewKey(), description, entries);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return await ReadAsync<TransactionResponse>(response);
    }

    public async Task<IntegrityReport> CheckIntegrityAsync() =>
        (await Client.GetFromJsonAsync<IntegrityReport>("/v1/integrity", Json, Ct))!;

    /// <summary>
    /// Reads the event feed from the start until <paramref name="done"/> is satisfied.
    /// The feed holds events back while an older database transaction is still open
    /// anywhere on the server, including in other test classes, so a test waits for
    /// its events instead of expecting them on the first read.
    /// </summary>
    public async Task<List<EventResponse>> ReadEventsUntilAsync(Func<List<EventResponse>, bool> done)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (true)
        {
            var events = new List<EventResponse>();
            var cursor = string.Empty;
            while (true)
            {
                var page = (await Client.GetFromJsonAsync<EventPage>($"/v1/events?limit=500&after={cursor}", Json, Ct))!;
                events.AddRange(page.Items);
                cursor = page.NextCursor;
                if (page.Items.Count < 500)
                {
                    break;
                }
            }

            if (done(events))
            {
                return events;
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, "The expected events did not appear in the feed.");
            await Task.Delay(50, Ct);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string? key, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        if (key is not null)
        {
            request.Headers.Add(Idempotent.KeyHeader, key);
        }

        return await Client.SendAsync(request, Ct);
    }
}
