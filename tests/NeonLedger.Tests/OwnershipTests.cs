using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NeonLedger.Api;
using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>
/// Two callers on one ledger. Each has its own books, and neither can see, name or change
/// anything in the other's. Every test here has one caller try something on the other's
/// account, transaction or payment.
/// </summary>
public sealed class OwnershipTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_caller_lists_its_own_accounts_and_nobody_elses()
    {
        var alice = await app.NewCallerAsync("lists-alice");
        var bob = await app.NewCallerAsync("lists-bob");
        var hers = new[] { await alice.CreateAccountAsync("Hers 1"), await alice.CreateAccountAsync("Hers 2") };
        var his = await bob.CreateAccountAsync("His");

        var aliceSees = (await alice.Client.GetFromJsonAsync<AccountPage>("/v1/accounts", Json, Ct))!;
        var bobSees = (await bob.Client.GetFromJsonAsync<AccountPage>("/v1/accounts", Json, Ct))!;

        Assert.Equal(hers.Select(a => a.Id), aliceSees.Items.Select(a => a.Id));
        Assert.Equal([his.Id], bobSees.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task Someone_elses_account_transaction_or_payment_answers_exactly_like_one_that_does_not_exist()
    {
        var alice = await app.NewCallerAsync("reads-alice");
        var bob = await app.NewCallerAsync("reads-bob");
        var payer = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var payee = await alice.CreateAccountAsync("Also hers");
        var transaction = await alice.PostOkAsync("Hers", Debit(payer, 10), Credit(payee, 10));
        var payment = await alice.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);

        // Each of hers, read by him, next to the same read of an id that was never issued.
        foreach (var path in new[] { "/v1/accounts/{0}", "/v1/accounts/{0}/entries", "/v1/transactions/{0}", "/v1/payments/{0}" })
        {
            var hers = path.Contains("transactions", StringComparison.Ordinal) ? transaction.Id : path.Contains("payments", StringComparison.Ordinal) ? payment.Id : payer.Id;
            var nobodys = Guid.CreateVersion7();

            Assert.Equal(HttpStatusCode.OK, (await alice.Client.GetAsync(string.Format(path, hers), Ct)).StatusCode);
            await AssertSameRefusalAsync(
                await bob.Client.GetAsync(string.Format(path, hers), Ct),
                hers,
                await bob.Client.GetAsync(string.Format(path, nobodys), Ct),
                nobodys,
                HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_transaction_cannot_put_money_into_or_take_it_out_of_someone_elses_account()
    {
        var alice = await app.NewCallerAsync("posts-alice");
        var bob = await app.NewCallerAsync("posts-bob");
        var hers = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var his = await bob.CreateFundedAccountAsync("His", 1_000);
        var nobodys = new AccountResponse(Guid.CreateVersion7(), "Nobody's", "USD", Domain.Direction.Credit, false, 0, 0, 0, DateTimeOffset.UtcNow);

        var take = await bob.PostAsync(NewKey(), "Help myself", Debit(hers, 500), Credit(his, 500));
        var give = await bob.PostAsync(NewKey(), "Unasked-for gift", Debit(his, 500), Credit(hers, 500));
        var missing = await bob.PostAsync(NewKey(), "To nowhere", Debit(his, 500), Credit(nobodys, 500));

        await AssertSameRefusalAsync(take, hers.Id, missing, nobodys.Id, HttpStatusCode.UnprocessableEntity);
        await AssertSameRefusalAsync(give, hers.Id, missing, nobodys.Id, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("account_not_found", await ReadCodeAsync(take));
        Assert.Equal(1_000, (await alice.GetAccountAsync(hers.Id)).Balance);
        Assert.Equal(1_000, (await bob.GetAccountAsync(his.Id)).Balance);
    }

    [Fact]
    public async Task Someone_elses_transaction_cannot_be_reversed()
    {
        var alice = await app.NewCallerAsync("reverses-alice");
        var bob = await app.NewCallerAsync("reverses-bob");
        var payer = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var payee = await alice.CreateAccountAsync("Also hers");
        var transaction = await alice.PostOkAsync("Hers", Debit(payer, 300), Credit(payee, 300));
        var nobodys = Guid.CreateVersion7();

        var his = await bob.ReverseAsync(NewKey(), transaction.Id);
        var missing = await bob.ReverseAsync(NewKey(), nobodys);

        await AssertSameRefusalAsync(his, transaction.Id, missing, nobodys, HttpStatusCode.NotFound);
        Assert.Equal(300, (await alice.GetAccountAsync(payee.Id)).Balance);

        // It is still hers to reverse.
        Assert.Equal(HttpStatusCode.Created, (await alice.ReverseAsync(NewKey(), transaction.Id)).StatusCode);
    }

    [Theory]
    [InlineData(PaymentRail.Instant, true)]
    [InlineData(PaymentRail.Instant, false)]
    [InlineData(PaymentRail.Ach, true)]
    [InlineData(PaymentRail.Ach, false)]
    public async Task A_payment_cannot_name_someone_elses_account_as_either_end(PaymentRail rail, bool theirsIsTheSource)
    {
        var alice = await app.NewCallerAsync($"pays-alice-{rail}-{theirsIsTheSource}");
        var bob = await app.NewCallerAsync($"pays-bob-{rail}-{theirsIsTheSource}");
        var hers = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var his = await bob.CreateFundedAccountAsync("His", 1_000);
        var nobodys = hers with { Id = Guid.CreateVersion7() };

        var refused = theirsIsTheSource
            ? await bob.CreatePaymentAsync(NewKey(), rail, hers, his, 400)
            : await bob.CreatePaymentAsync(NewKey(), rail, his, hers, 400);
        var missing = theirsIsTheSource
            ? await bob.CreatePaymentAsync(NewKey(), rail, nobodys, his, 400)
            : await bob.CreatePaymentAsync(NewKey(), rail, his, nobodys, 400);

        await AssertSameRefusalAsync(refused, hers.Id, missing, nobodys.Id, HttpStatusCode.UnprocessableEntity);
        var after = await alice.GetAccountAsync(hers.Id);
        Assert.Equal((1_000, 0), (after.Balance, after.Held));
        var mine = await bob.GetAccountAsync(his.Id);
        Assert.Equal((1_000, 0), (mine.Balance, mine.Held));
    }

    [Fact]
    public async Task Someone_elses_payment_cannot_be_settled_canceled_or_returned()
    {
        var alice = await app.NewCallerAsync("moves-alice");
        var bob = await app.NewCallerAsync("moves-bob");
        var payer = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var payee = await alice.CreateAccountAsync("Also hers");
        var pending = await alice.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var settled = await alice.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        Assert.Equal(HttpStatusCode.OK, (await alice.SettleAsync(NewKey(), settled.Id)).StatusCode);
        var nobodys = Guid.CreateVersion7();

        await AssertSameRefusalAsync(await bob.SettleAsync(NewKey(), pending.Id), pending.Id, await bob.SettleAsync(NewKey(), nobodys), nobodys, HttpStatusCode.NotFound);
        await AssertSameRefusalAsync(await bob.CancelAsync(NewKey(), pending.Id), pending.Id, await bob.CancelAsync(NewKey(), nobodys), nobodys, HttpStatusCode.NotFound);
        await AssertSameRefusalAsync(await bob.ReturnAsync(NewKey(), settled.Id), settled.Id, await bob.ReturnAsync(NewKey(), nobodys), nobodys, HttpStatusCode.NotFound);

        Assert.Equal(PaymentStatus.Pending, (await alice.GetPaymentAsync(pending.Id)).Status);
        Assert.Equal(PaymentStatus.Settled, (await alice.GetPaymentAsync(settled.Id)).Status);
    }

    [Fact]
    public async Task A_settlement_run_over_http_settles_the_callers_own_payments_and_the_command_settles_everyones()
    {
        var alice = await app.NewCallerAsync("settles-alice");
        var bob = await app.NewCallerAsync("settles-bob");
        var hers = await alice.CreatePaymentOkAsync(PaymentRail.Ach, await alice.CreateFundedAccountAsync("Hers", 1_000), await alice.CreateAccountAsync("Her biller"), 100);
        var his = await bob.CreatePaymentOkAsync(PaymentRail.Ach, await bob.CreateFundedAccountAsync("His", 1_000), await bob.CreateAccountAsync("His biller"), 100);

        var run = await bob.RunSettlementAsync();

        Assert.Equal(1, run.PaymentsSettled);
        Assert.Equal(his.DestinationAccountId, Assert.Single(run.Batches).DestinationAccountId);
        Assert.Equal(PaymentStatus.Settled, (await bob.GetPaymentAsync(his.Id)).Status);
        Assert.Equal(PaymentStatus.Pending, (await alice.GetPaymentAsync(hers.Id)).Status);

        var (exitCode, _) = await app.RunCommandAsync("settle");

        Assert.Equal(0, exitCode);
        Assert.Equal(PaymentStatus.Settled, (await alice.GetPaymentAsync(hers.Id)).Status);

        // The batch the command posted for her payment is hers, and she can read it.
        var settledPayment = await alice.GetPaymentAsync(hers.Id);
        Assert.Equal("Settlement of 1 payment", (await alice.GetTransactionAsync(settledPayment.SettlementTransactionId!.Value)).Description);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.Client.GetAsync($"/v1/transactions/{settledPayment.SettlementTransactionId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_event_feed_shows_a_caller_its_own_events_only_and_pages_through_them_without_gaps()
    {
        var alice = await app.NewCallerAsync("feeds-alice");
        var bob = await app.NewCallerAsync("feeds-bob");
        var (herPayer, herPayee) = (await alice.CreateFundedAccountAsync("Hers", 1_000), await alice.CreateAccountAsync("Also hers"));
        var (hisPayer, hisPayee) = (await bob.CreateFundedAccountAsync("His", 1_000), await bob.CreateAccountAsync("Also his"));
        var hers = new List<Guid>();
        var his = new List<Guid>();
        for (var i = 1; i <= 4; i++)
        {
            // Interleaved, so each caller's events have the other's between them in the feed.
            hers.Add((await alice.PostOkAsync($"Hers {i}", Debit(herPayer, i), Credit(herPayee, i))).Id);
            his.Add((await bob.PostOkAsync($"His {i}", Debit(hisPayer, i), Credit(hisPayee, i))).Id);
        }

        var aliceSees = await alice.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == hers[^1]));
        var bobSees = await bob.ReadEventsUntilAsync(all => all.Any(e => IdOf(e) == his[^1]));

        // One for the opening deposit, then her four. None of his.
        Assert.Equal(hers, aliceSees.Skip(1).Select(IdOf));
        Assert.Equal(his, bobSees.Skip(1).Select(IdOf));

        var paged = new List<Guid>();
        var cursor = string.Empty;
        while (true)
        {
            var page = (await bob.Client.GetFromJsonAsync<EventPage>($"/v1/events?limit=2&after={cursor}", Json, Ct))!;
            paged.AddRange(page.Items.Select(IdOf));
            cursor = page.NextCursor;
            if (page.Items.Count < 2)
            {
                break;
            }
        }

        Assert.Equal(bobSees.Select(IdOf), paged);
    }

    [Fact]
    public async Task The_integrity_check_over_http_covers_the_callers_accounts_and_the_command_covers_everyones()
    {
        var alice = await app.NewCallerAsync("checks-alice");
        var bob = await app.NewCallerAsync("checks-bob");
        var hers = await alice.CreateFundedAccountAsync("Hers", 1_000);
        await bob.CreateFundedAccountAsync("His", 1_000);
        await using var connection = await app.OpenConnectionAsync();
        try
        {
            // Break one of her balances behind the application's back.
            await ExecuteAsync(connection, $"UPDATE accounts SET balance = balance + 1 WHERE id = '{hers.Id}'");

            var herReport = await alice.CheckIntegrityAsync();
            var hisReport = await bob.CheckIntegrityAsync();
            var (exitCode, output) = await app.RunCommandAsync("integrity");

            Assert.False(herReport.Consistent);
            Assert.Equal(hers.Id, Assert.Single(herReport.Mismatches).AccountId);
            Assert.Equal(2, herReport.AccountsChecked);
            Assert.True(hisReport.Consistent);
            Assert.Equal(2, hisReport.AccountsChecked);
            Assert.Empty(hisReport.Mismatches);
            Assert.Equal(1, exitCode);
            Assert.Contains($"Account {hers.Id}: balance is 1001, its entries add up to 1000.", output);
            Assert.Contains("Not consistent", output);
        }
        finally
        {
            await ExecuteAsync(connection, $"UPDATE accounts SET balance = balance - 1 WHERE id = '{hers.Id}'");
        }

        var (repaired, repairedOutput) = await app.RunCommandAsync("integrity");
        Assert.Equal(0, repaired);
        Assert.StartsWith("Consistent:", repairedOutput, StringComparison.Ordinal);
    }

    /// <summary>
    /// The refusal for something that belongs to another caller must be the refusal for
    /// something that does not exist: same status, same code, same words. Any difference
    /// would tell a caller which ids are real.
    /// </summary>
    private static async Task AssertSameRefusalAsync(HttpResponseMessage theirs, Guid theirId, HttpResponseMessage missing, Guid missingId, HttpStatusCode expected)
    {
        Assert.Equal(expected, missing.StatusCode);
        Assert.Equal(expected, theirs.StatusCode);
        Assert.Equal(await DescribeAsync(missing, missingId), await DescribeAsync(theirs, theirId));
    }

    private static async Task<string> DescribeAsync(HttpResponseMessage response, Guid id)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var problem = document.RootElement;
        string Text(string name) => problem.TryGetProperty(name, out var value) ? value.ToString() : "(none)";
        return $"{Text("type")} | {Text("title")} | {Text("status")} | {Text("code")} | {Text("detail")}".Replace(id.ToString(), "<id>", StringComparison.Ordinal);
    }

    private static async Task ExecuteAsync(Npgsql.NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static Guid IdOf(EventResponse e) => e.Data.GetProperty("id").GetGuid();
}
