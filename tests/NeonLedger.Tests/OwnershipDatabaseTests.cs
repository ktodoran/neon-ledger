using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using Npgsql;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>
/// One caller's books are kept apart from another's by PostgreSQL as well as by the
/// application. These write SQL directly, as a script or a second service might.
/// </summary>
public sealed class OwnershipDatabaseTests(LedgerApp app) : IClassFixture<LedgerApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_entry_cannot_join_one_callers_account_to_another_callers_transaction(bool bothAccountsAreHers)
    {
        var alice = await app.NewCallerAsync($"entry-alice-{bothAccountsAreHers}");
        var bob = await app.NewCallerAsync($"entry-bob-{bothAccountsAreHers}");
        var hers = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var other = bothAccountsAreHers ? await alice.CreateAccountAsync("Also hers") : await bob.CreateAccountAsync("His");
        await using var connection = await app.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var id = Guid.NewGuid();

        // A transaction of his, balanced, that takes from her account.
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connection,
            $"""
            INSERT INTO transactions (id, owner_id, description, currency, posted_at) VALUES ('{id}', '{bob.CallerId}', 'Hand-written', 'USD', now());
            INSERT INTO entries (transaction_id, account_id, direction, amount, balance_after) VALUES ('{id}', '{other.Id}', 'credit', 500, 500);
            INSERT INTO entries (transaction_id, account_id, direction, amount, balance_after) VALUES ('{id}', '{hers.Id}', 'debit', 500, 500);
            """));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Contains("belong to different callers", error.MessageText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_payment_cannot_name_another_callers_account(bool theirsIsTheSource)
    {
        var alice = await app.NewCallerAsync($"payment-alice-{theirsIsTheSource}");
        var bob = await app.NewCallerAsync($"payment-bob-{theirsIsTheSource}");
        var hers = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var his = await bob.CreateFundedAccountAsync("His", 1_000);
        var (source, destination) = theirsIsTheSource ? (hers, his) : (his, hers);
        await using var connection = await app.OpenConnectionAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connection,
            $"""
            INSERT INTO payments (id, owner_id, rail, status, source_account_id, destination_account_id, amount, currency, description, effective_date, created_at, updated_at)
            VALUES ('{Guid.NewGuid()}', '{bob.CallerId}', 'ach', 'pending', '{source.Id}', '{destination.Id}', 100, 'USD', 'Hand-written', current_date, now(), now())
            """));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Contains("belongs to a different caller", error.MessageText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("accounts")]
    [InlineData("transactions")]
    [InlineData("payments")]
    [InlineData("events")]
    public async Task An_owner_cannot_be_changed(string table)
    {
        var alice = await app.NewCallerAsync($"fixed-alice-{table}");
        var bob = await app.NewCallerAsync($"fixed-bob-{table}");
        var payer = await alice.CreateFundedAccountAsync("Hers", 1_000);
        var payee = await alice.CreateAccountAsync("Also hers");
        await alice.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 100);
        await using var connection = await app.OpenConnectionAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            connection,
            $"UPDATE {table} SET owner_id = '{bob.CallerId}' WHERE owner_id = '{alice.CallerId}'"));

        Assert.Equal(PostgresErrorCodes.RestrictViolation, error.SqlState);
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT count(*) FROM {table} WHERE owner_id = '{bob.CallerId}'"));
    }

    [Fact]
    public async Task The_application_writes_pass_the_same_rules()
    {
        // The rules above would be easy to satisfy by refusing everything. Ordinary work
        // by two callers side by side goes through them untouched.
        var alice = await app.NewCallerAsync("works-alice");
        var bob = await app.NewCallerAsync("works-bob");
        foreach (var caller in new[] { alice, bob })
        {
            var payer = await caller.CreateFundedAccountAsync("Payer", 1_000);
            var payee = await caller.CreateAccountAsync("Payee");
            await caller.PostOkAsync("Transfer", Debit(payer, 100), Credit(payee, 100));
            var payment = await caller.CreatePaymentOkAsync(PaymentRail.Ach, payer, payee, 200);
            await caller.RunSettlementAsync();
            Assert.Equal(PaymentStatus.Settled, (await caller.GetPaymentAsync(payment.Id)).Status);
            Assert.Equal(300, (await caller.GetAccountAsync(payee.Id)).Balance);
            Assert.True((await caller.CheckIntegrityAsync()).Consistent);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }
}
