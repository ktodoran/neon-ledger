using System.Net;
using System.Net.Http.Json;
using NeonLedger.Access;
using NeonLedger.Api;
using NeonLedger.Domain;
using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>
/// Effective dates and settlement runs. A run settles everything due in the database, and
/// the tests here share one, so each looks only at batches for the accounts it opened.
/// </summary>
public sealed class SettlementTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_payment_is_effective_the_day_it_is_made_unless_it_says_otherwise()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var nextWeek = Today.AddDays(7);
        var lastWeek = Today.AddDays(-7);

        var ach = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var later = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100, effectiveDate: nextWeek);
        var overdue = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100, effectiveDate: lastWeek);
        var instant = await app.CreatePaymentOkAsync(PaymentRail.Instant, payer, payee, 100);

        Assert.Equal(Today, ach.EffectiveDate);
        Assert.Equal(nextWeek, later.EffectiveDate);
        Assert.Equal(lastWeek, overdue.EffectiveDate);
        Assert.Equal(Today, instant.EffectiveDate);
        Assert.Equal(nextWeek, (await app.GetPaymentAsync(later.Id)).EffectiveDate);
    }

    [Fact]
    public async Task An_instant_payment_cannot_be_dated()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");

        var response = await app.CreatePaymentAsync(NewKey(), PaymentRail.Instant, payer, payee, 100, effectiveDate: Today.AddDays(1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ReadCodeAsync(response));
        Assert.Equal(0, (await app.GetAccountAsync(payee.Id)).Balance);
    }

    [Fact]
    public async Task A_run_settles_what_is_due_in_one_transaction_and_leaves_the_rest()
    {
        var jordan = await app.CreateFundedAccountAsync("Jordan", 50_000);
        var riley = await app.CreateFundedAccountAsync("Riley", 50_000);
        var biller = await app.CreateAccountAsync("Biller");
        var electric = await app.CreatePaymentOkAsync(PaymentRail.Ach, jordan, biller, 12_000, "Electric bill");
        var water = await app.CreatePaymentOkAsync(PaymentRail.Ach, riley, biller, 4_000, "Water bill");
        var rent = await app.CreatePaymentOkAsync(PaymentRail.Ach, jordan, biller, 30_000, "Rent", Today.AddDays(3));

        var run = await app.RunSettlementAsync();

        var batch = Assert.Single(run.Batches, b => b.DestinationAccountId == biller.Id);
        Assert.Equal(Today, run.AsOf);
        Assert.Equal((2, 16_000L, "USD"), (batch.Payments, batch.Amount, batch.Currency));
        Assert.DoesNotContain(run.Failed, f => f.DestinationAccountId == biller.Id);

        // One transaction: a debit for each payment, each saying whose it is, and one credit.
        var transaction = await app.GetTransactionAsync(batch.TransactionId);
        Assert.Equal("Settlement of 2 payments", transaction.Description);
        Assert.Equal(
            [
                (jordan.Id, Direction.Debit, 12_000L, (Guid?)electric.Id),
                (riley.Id, Direction.Debit, 4_000L, (Guid?)water.Id),
                (biller.Id, Direction.Credit, 16_000L, null),
            ],
            transaction.Entries.Select(e => (e.AccountId, e.Direction, e.Amount, e.PaymentId)));

        foreach (var payment in new[] { electric, water })
        {
            var settled = await app.GetPaymentAsync(payment.Id);
            Assert.Equal(PaymentStatus.Settled, settled.Status);
            Assert.Equal(batch.TransactionId, settled.SettlementTransactionId);
        }

        // The payment that is not due yet is untouched, and so is its hold.
        Assert.Equal(PaymentStatus.Pending, (await app.GetPaymentAsync(rent.Id)).Status);
        var payer = await app.GetAccountAsync(jordan.Id);
        Assert.Equal((38_000L, 30_000L, 8_000L), (payer.Balance, payer.Held, payer.Available));
        Assert.Equal(16_000, (await app.GetAccountAsync(biller.Id)).Balance);
    }

    [Fact]
    public async Task The_account_every_payment_goes_to_is_written_once_per_batch()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 50_000);
        var settlement = await app.CreateAccountAsync("Busy settlement account");
        for (var i = 0; i < 12; i++)
        {
            await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, settlement, 1_000);
        }

        await app.RunSettlementAsync();

        var entries = await app.Client.GetFromJsonAsync<EntryPage>($"/v1/accounts/{settlement.Id}/entries", Json, Ct);
        var only = Assert.Single(entries!.Items);
        Assert.Equal((Direction.Credit, 12_000L, 12_000L), (only.Direction, only.Amount, only.BalanceAfter));
    }

    [Fact]
    public async Task Payments_to_different_accounts_settle_in_separate_batches()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var first = await app.CreateAccountAsync("First biller");
        var second = await app.CreateAccountAsync("Second biller");
        await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, first, 100);
        await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, second, 200);

        var run = await app.RunSettlementAsync();

        var toFirst = Assert.Single(run.Batches, b => b.DestinationAccountId == first.Id);
        var toSecond = Assert.Single(run.Batches, b => b.DestinationAccountId == second.Id);
        Assert.NotEqual(toFirst.TransactionId, toSecond.TransactionId);
        Assert.Equal((1, 100L), (toFirst.Payments, toFirst.Amount));
        Assert.Equal("Settlement of 1 payment", (await app.GetTransactionAsync(toFirst.TransactionId)).Description);
    }

    [Fact]
    public async Task A_run_for_a_later_date_settles_what_is_due_by_then()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var inThree = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100, effectiveDate: Today.AddDays(3));
        var inNine = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100, effectiveDate: Today.AddDays(9));

        var run = await app.RunSettlementAsync(Today.AddDays(5));

        Assert.Equal(Today.AddDays(5), run.AsOf);
        Assert.Equal(1, Assert.Single(run.Batches, b => b.DestinationAccountId == payee.Id).Payments);
        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(inThree.Id)).Status);
        Assert.Equal(PaymentStatus.Pending, (await app.GetPaymentAsync(inNine.Id)).Status);
    }

    [Fact]
    public async Task A_second_run_finds_nothing_left_to_settle()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        await app.RunSettlementAsync();

        var again = await app.RunSettlementAsync();

        Assert.DoesNotContain(again.Batches, b => b.DestinationAccountId == payee.Id);
        Assert.Equal(100, (await app.GetAccountAsync(payee.Id)).Balance);
    }

    [Fact]
    public async Task More_payments_than_fit_in_one_transaction_settle_in_several()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 1_000_000);
        var payee = await app.CreateAccountAsync("Payee");
        const int count = SettlementRunner.MaxBatchSize + 21;
        for (var i = 0; i < count; i++)
        {
            await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 10);
        }

        var run = await app.RunSettlementAsync();

        var batches = run.Batches.Where(b => b.DestinationAccountId == payee.Id).ToList();
        Assert.Equal([SettlementRunner.MaxBatchSize, 21], batches.Select(b => b.Payments));
        Assert.Equal(count * 10, (await app.GetAccountAsync(payee.Id)).Balance);
        Assert.Equal(0, (await app.GetAccountAsync(payer.Id)).Held);
    }

    [Fact]
    public async Task One_payment_from_a_batch_can_come_back_without_disturbing_the_others()
    {
        var jordan = await app.CreateFundedAccountAsync("Jordan", 10_000);
        var riley = await app.CreateFundedAccountAsync("Riley", 10_000);
        var biller = await app.CreateAccountAsync("Biller");
        var bounced = await app.CreatePaymentOkAsync(PaymentRail.Ach, jordan, biller, 1_200, "Electric bill");
        var kept = await app.CreatePaymentOkAsync(PaymentRail.Ach, riley, biller, 400, "Water bill");
        var batch = Assert.Single((await app.RunSettlementAsync()).Batches, b => b.DestinationAccountId == biller.Id);

        var response = await app.ReturnAsync(NewKey(), bounced.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var returned = await ReadAsync<PaymentResponse>(response);
        Assert.Equal(PaymentStatus.Returned, returned.Status);
        Assert.Equal(batch.TransactionId, returned.SettlementTransactionId);
        Assert.Equal(10_000, (await app.GetAccountAsync(jordan.Id)).Balance);
        Assert.Equal(9_600, (await app.GetAccountAsync(riley.Id)).Balance);
        Assert.Equal(400, (await app.GetAccountAsync(biller.Id)).Balance);
        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(kept.Id)).Status);
    }

    [Fact]
    public async Task A_transaction_that_settled_or_returned_a_payment_cannot_be_reversed_directly()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var byRun = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var batch = Assert.Single((await app.RunSettlementAsync()).Batches, b => b.DestinationAccountId == payee.Id);
        var byHand = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var settled = await ReadAsync<PaymentResponse>(await app.SettleAsync(NewKey(), byHand.Id));
        var returned = await ReadAsync<PaymentResponse>(await app.ReturnAsync(NewKey(), byHand.Id));

        Guid[] transactions = [batch.TransactionId, settled.SettlementTransactionId!.Value, returned.ReturnTransactionId!.Value];
        foreach (var id in transactions)
        {
            var response = await app.ReverseAsync(NewKey(), id);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("transaction_belongs_to_payment", await ReadCodeAsync(response));
        }

        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(byRun.Id)).Status);
        Assert.Equal(100, (await app.GetAccountAsync(payee.Id)).Balance);
    }

    [Fact]
    public async Task The_feed_tells_a_batch_as_one_posting_followed_by_each_payment_settling()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var first = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var second = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 200);
        var batch = Assert.Single((await app.RunSettlementAsync()).Batches, b => b.DestinationAccountId == payee.Id);

        var events = await app.ReadEventsUntilAsync(all => all.Count(e =>
            e.Type == "payment.settled" && e.Data.GetProperty("settlementTransactionId").GetGuid() == batch.TransactionId) == 2);

        var posting = events.FindIndex(e => e.Type == "transaction.posted" && e.Data.GetProperty("id").GetGuid() == batch.TransactionId);
        var settled = events.Skip(posting + 1).Where(e => e.Type == "payment.settled").Take(2).ToList();
        Assert.True(posting >= 0);
        Assert.Equal([first.Id, second.Id], settled.Select(e => e.Data.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task An_accounts_entries_say_which_payment_each_was_for()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var payment = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        await app.RunSettlementAsync();

        var entries = await app.Client.GetFromJsonAsync<EntryPage>($"/v1/accounts/{payer.Id}/entries", Json, Ct);

        Assert.Equal(payment.Id, entries!.Items[0].PaymentId);
        Assert.Null(entries.Items[^1].PaymentId);
    }

    [Fact]
    public async Task A_run_needs_a_key_that_may_write_and_no_idempotency_key()
    {
        var key = await app.IssueKeyAsync("settlement-watcher", AccessLevel.Read);
        using var readOnly = app.CreateClient(key.Token);

        var refused = await readOnly.PostAsJsonAsync("/v1/settlement-runs", new SettlementRunRequest(null), Json, Ct);
        var bare = await app.Client.PostAsync("/v1/settlement-runs", content: null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bare.StatusCode);
    }

    [Fact]
    public async Task The_settle_command_runs_settlement_and_reports_it()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var payee = await app.CreateAccountAsync("Payee");
        var due = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        var later = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100, effectiveDate: Today.AddDays(30));

        var (exitCode, output) = await RunCommandAsync("settle");
        var (laterExitCode, laterOutput) = await RunCommandAsync("settle", "--as-of", Today.AddDays(30).ToString("yyyy-MM-dd"));
        var (badExitCode, _) = await RunCommandAsync("settle", "--as-of", "tomorrow");

        Assert.Equal((0, 0, 2), (exitCode, laterExitCode, badExitCode));
        Assert.Contains($"effective on or before {Today:yyyy-MM-dd}", output);
        Assert.Contains($"effective on or before {Today.AddDays(30):yyyy-MM-dd}", laterOutput);
        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(due.Id)).Status);
        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(later.Id)).Status);
    }

    private async Task<(int ExitCode, string Output)> RunCommandAsync(params string[] args)
    {
        await using var scope = app.CreateScope();
        using var output = new StringWriter();
        var exitCode = await AdminCommands.RunAsync(args, scope.ServiceProvider, output, Ct);
        return (exitCode, output.ToString());
    }
}
