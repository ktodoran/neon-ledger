using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NeonLedger.Access;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Domain;
using Npgsql;

namespace NeonLedger.Tests.Infrastructure;

/// <summary>
/// The real application, in process, on its own freshly migrated database.
/// Used as a class fixture: tests in one class share a database, classes do not.
/// <see cref="LedgerCaller.Client"/> carries an API key that may write, for a caller named "tests".
/// </summary>
public sealed class LedgerApp(PostgresServer server) : LedgerCaller, IAsyncLifetime
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private WebApplicationFactory<Program>? _factory;
    private string _connectionString = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connectionString = await server.CreateDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Ledger", _connectionString);

            // A failed run prints everything the application logged. Keep that to what
            // matters: no line per request, and not the probe for the migration history
            // table, which fails by design on a new database.
            builder.UseSetting("Logging:LogLevel:Default", "Warning");
            builder.UseSetting("Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command", "None");
        });

        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.MigrateAsync();
        var key = await IssueKeyAsync("tests");
        CallerId = key.CallerId;
        Client = CreateClient(key.Token);
    }

    /// <summary>Issues an API key, as <c>keys create</c> does.</summary>
    public async Task<IssuedKey> IssueKeyAsync(string caller, AccessLevel access = AccessLevel.Write)
    {
        await using var scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<KeyIssuer>().CreateAsync(caller, access, Ct);
    }

    /// <summary>
    /// A second caller with a key of its own and the same helpers. What it opens is its own,
    /// and it starts with nothing.
    /// </summary>
    public async Task<LedgerCaller> NewCallerAsync(string name, AccessLevel access = AccessLevel.Write)
    {
        var key = await IssueKeyAsync(name, access);
        return new LedgerCaller(CreateClient(key.Token), key.CallerId);
    }

    /// <summary>A client that presents <paramref name="token"/> as its API key, or none when it is null.</summary>
    public HttpClient CreateClient(string? token)
    {
        var client = _factory!.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return client;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    /// <summary>
    /// The same application on the same database with some of its services replaced, for a
    /// test that needs a clock it can move or a receiver it controls. The caller disposes it.
    /// </summary>
    public WebApplicationFactory<Program> With(Action<IServiceCollection> services, params (string Key, string Value)[] settings) =>
        _factory!.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services);
        });

    /// <summary>Runs a command the way the program does, with its output captured.</summary>
    public async Task<(int ExitCode, string Output)> RunCommandAsync(params string[] args)
    {
        using var output = new StringWriter();
        var exitCode = await AdminCommands.RunAsync(args, _factory!.Services, output, Ct);
        return (exitCode, output.ToString());
    }

    /// <summary>A service scope from the running application, for tests below the HTTP layer.</summary>
    public AsyncServiceScope CreateScope() => _factory!.Services.CreateAsyncScope();

    /// <summary>A direct connection, for tests that go around the application.</summary>
    public async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    /// <summary>Today on the ledger's calendar, which is UTC.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;

    /// <summary>The <c>code</c> field of a problem response.</summary>
    public static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    public static string NewKey() => Guid.NewGuid().ToString();

    public static EntryRequest Debit(AccountResponse account, long amount) => new(account.Id, Direction.Debit, amount);

    public static EntryRequest Credit(AccountResponse account, long amount) => new(account.Id, Direction.Credit, amount);
}
