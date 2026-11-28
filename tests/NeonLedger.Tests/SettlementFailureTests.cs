using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;

namespace NeonLedger.Tests;

/// <summary>
/// A batch the ledger refuses. It takes going around the application to make one: here the
/// receiving account's balance is set by hand to the edge of what a balance can hold.
/// </summary>
public sealed class SettlementFailureTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_batch_the_ledger_refuses_is_reported_and_its_payments_stay_pending_while_others_settle()
    {
        var payer = await app.CreateFundedAccountAsync("Payer", 10_000);
        var full = await app.CreateAccountAsync("Account that cannot take more");
        var fine = await app.CreateAccountAsync("Ordinary account");
        var stuck = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, full, 1_000);
        var through = await app.CreatePaymentOkAsync(PaymentRail.Ach, payer, fine, 2_000);
        await using (var connection = await app.OpenConnectionAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE accounts SET balance = 9223372036854775807 WHERE id = @id";
            command.Parameters.AddWithValue("id", full.Id);
            await command.ExecuteNonQueryAsync(Ct);
        }

        var run = await app.RunSettlementAsync();

        var failure = Assert.Single(run.Failed);
        Assert.Equal((full.Id, "balance_out_of_range"), (failure.DestinationAccountId, failure.Code));
        Assert.Equal(fine.Id, Assert.Single(run.Batches).DestinationAccountId);
        Assert.Equal(PaymentStatus.Pending, (await app.GetPaymentAsync(stuck.Id)).Status);
        Assert.Equal(PaymentStatus.Settled, (await app.GetPaymentAsync(through.Id)).Status);
        var source = await app.GetAccountAsync(payer.Id);
        Assert.Equal((8_000L, 1_000L), (source.Balance, source.Held));
    }
}
