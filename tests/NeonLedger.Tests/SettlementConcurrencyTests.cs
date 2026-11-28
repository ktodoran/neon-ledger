using System.Net;
using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

public sealed class SettlementConcurrencyTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Runs_that_overlap_settle_every_payment_exactly_once()
    {
        var payers = new List<Api.AccountResponse>();
        for (var i = 0; i < 4; i++)
        {
            payers.Add(await app.CreateFundedAccountAsync($"Payer {i}", 100_000));
        }

        var billers = new[] { await app.CreateAccountAsync("Biller A"), await app.CreateAccountAsync("Biller B") };
        const int count = 240;
        var payments = new List<Api.PaymentResponse>();
        for (var i = 0; i < count; i++)
        {
            payments.Add(await app.CreatePaymentOkAsync(PaymentRail.Ach, payers[i % payers.Count], billers[i % billers.Length], 100));
        }

        var runs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => app.RunSettlementAsync(), Ct)));

        // Whatever each run took, together they took every payment once.
        Assert.Equal(count, runs.Sum(run => run.PaymentsSettled));
        Assert.All(runs, run => Assert.Empty(run.Failed));
        foreach (var payment in payments)
        {
            Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(payment.Id)).Status);
        }

        Assert.Equal(count * 100, (await app.GetAccountAsync(billers[0].Id)).Balance + (await app.GetAccountAsync(billers[1].Id)).Balance);
        Assert.All(payers, payer => Assert.Equal(0, app.GetAccountAsync(payer.Id).GetAwaiter().GetResult().Held));
        Assert.True((await app.CheckIntegrityAsync()).Consistent);
    }

    [Fact]
    public async Task A_run_racing_cancellations_settles_or_cancels_each_payment_never_both()
    {
        var payer = await app.CreateFundedAccountAsync("Racing payer", 100_000);
        var biller = await app.CreateAccountAsync("Racing biller");
        var payments = new List<Api.PaymentResponse>();
        for (var i = 0; i < 40; i++)
        {
            payments.Add(await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, biller, 100));
        }

        var cancels = payments.Select(payment => Task.Run(() => app.CancelAsync(NewKey(), payment.Id), Ct)).ToList();
        var run = Task.Run(() => app.RunSettlementAsync(), Ct);
        var canceled = (await Task.WhenAll(cancels)).Count(response => response.StatusCode == HttpStatusCode.OK);
        await run;
        // A run skips a payment whose cancellation is still in flight. One more picks up
        // any that were skipped and then not canceled after all.
        await app.RunSettlementAsync();

        var settled = 0;
        foreach (var payment in payments)
        {
            var status = (await app.GetPaymentAsync(payment.Id)).Status;
            Assert.Contains(status, new[] { PaymentStatus.Settled, PaymentStatus.Canceled });
            settled += status == PaymentStatus.Settled ? 1 : 0;
        }

        Assert.Equal(payments.Count, settled + canceled);
        Assert.Equal(settled * 100, (await app.GetAccountAsync(biller.Id)).Balance);
        var source = await app.GetAccountAsync(payer.Id);
        Assert.Equal((100_000 - (settled * 100), 0L), (source.Balance, source.Held));
        Assert.True((await app.CheckIntegrityAsync()).Consistent);
    }
}
