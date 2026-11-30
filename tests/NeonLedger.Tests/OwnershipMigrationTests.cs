using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Payments;
using NeonLedger.Tests.Infrastructure;
using Npgsql;
using static NeonLedger.Tests.Infrastructure.LedgerApp;

namespace NeonLedger.Tests;

/// <summary>What happens to a ledger that already held accounts when they came to have owners.</summary>
public sealed class OwnershipMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task What_a_ledger_already_held_goes_to_one_caller_and_a_key_for_that_caller_reaches_all_of_it()
    {
        var connectionString = await server.CreateDatabaseAsync();
        await using var factory = Start(connectionString);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database;
            await database.GetService<IMigrator>().MigrateAsync("Webhooks", Ct);
        }

        // A ledger from before: a deposit, a pending payment holding part of it, and the event for the deposit.
        var (settlement, customer, biller, deposit, payment) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(
            connection,
            $$"""
            BEGIN;
            INSERT INTO accounts (id, name, currency, normal_balance, allow_negative, balance, held, created_at) VALUES
                ('{{settlement}}', 'Old settlement', 'USD', 'debit', true, 500, 0, now()),
                ('{{customer}}', 'Old customer', 'USD', 'credit', false, 500, 100, now()),
                ('{{biller}}', 'Old biller', 'USD', 'credit', false, 0, 0, now());
            INSERT INTO transactions (id, description, currency, posted_at) VALUES ('{{deposit}}', 'Old deposit', 'USD', now());
            INSERT INTO entries (transaction_id, account_id, direction, amount, balance_after) VALUES
                ('{{deposit}}', '{{settlement}}', 'debit', 500, 500),
                ('{{deposit}}', '{{customer}}', 'credit', 500, 500);
            INSERT INTO payments (id, rail, status, source_account_id, destination_account_id, amount, currency, description, effective_date, created_at, updated_at)
                VALUES ('{{payment}}', 'ach', 'pending', '{{customer}}', '{{biller}}', 100, 'USD', 'Old bill', current_date, now(), now());
            INSERT INTO events (type, payload, occurred_at) VALUES ('transaction.posted', '{"id":"{{deposit}}"}', now());
            COMMIT;
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.MigrateAsync(Ct);
        }

        foreach (var table in new[] { "accounts", "transactions", "payments", "events" })
        {
            Assert.Equal(
                "before-ownership",
                await ScalarAsync(connection, $"SELECT string_agg(DISTINCT c.name, ',') FROM {table} t JOIN callers c ON c.id = t.owner_id"));
        }

        // The caller exists and has no key. Issuing one is how its books are reached.
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT count(*) FROM api_keys"));
        var inheritor = await CallerAsync(factory, "before-ownership");
        var newcomer = await CallerAsync(factory, "newcomer");

        var inherited = (await inheritor.Client.GetFromJsonAsync<AccountPage>("/v1/accounts", Json, Ct))!;
        Assert.Equal(new[] { settlement, customer, biller }.Order(), inherited.Items.Select(a => a.Id).Order());
        Assert.Empty((await newcomer.Client.GetFromJsonAsync<AccountPage>("/v1/accounts", Json, Ct))!.Items);
        Assert.Empty((await newcomer.Client.GetFromJsonAsync<EventPage>("/v1/events", Json, Ct))!.Items);
        Assert.True((await inheritor.CheckIntegrityAsync()).Consistent);

        // And it is a working ledger, not an archive: the old payment settles on the old accounts.
        var run = await inheritor.RunSettlementAsync();
        Assert.Equal(1, run.PaymentsSettled);
        Assert.Equal(PaymentStatus.Settled, (await inheritor.GetPaymentAsync(payment)).Status);
        Assert.Equal(100, (await inheritor.GetAccountAsync(biller)).Balance);
        Assert.True((await inheritor.CheckIntegrityAsync()).Consistent);
    }

    [Fact]
    public async Task Going_back_a_version_and_forward_again_leaves_a_ledger_that_works()
    {
        var connectionString = await server.CreateDatabaseAsync();
        await using var factory = Start(connectionString);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.MigrateAsync(Ct);
        }

        var first = await CallerAsync(factory, "first");
        var payer = await first.CreateFundedAccountAsync("Payer", 1_000);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database;
            await database.GetService<IMigrator>().MigrateAsync("Webhooks", Ct);
            await database.MigrateAsync(Ct);
        }

        // Ownership was lost on the way down, so everything is now the placeholder's.
        var inheritor = await CallerAsync(factory, "before-ownership");
        Assert.Equal(1_000, (await inheritor.GetAccountAsync(payer.Id)).Balance);
        Assert.Empty((await first.Client.GetFromJsonAsync<AccountPage>("/v1/accounts", Json, Ct))!.Items);
        Assert.True((await inheritor.CheckIntegrityAsync()).Consistent);
    }

    private static async Task<LedgerCaller> CallerAsync(WebApplicationFactory<Program> factory, string name)
    {
        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(["keys", "create", name, "--quiet"], factory.Services, output, Ct));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", output.ToString().Trim());
        return new LedgerCaller(client, Guid.Empty);
    }

    private static WebApplicationFactory<Program> Start(string connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Ledger", connectionString);
        });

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
