using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NeonLedger;
using NeonLedger.Access;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Events;
using NeonLedger.Idempotency;
using NeonLedger.Ledger;
using NeonLedger.Payments;
using NeonLedger.Webhooks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<LedgerDbContext>((services, options) =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Ledger")
        ?? throw new InvalidOperationException("Set ConnectionStrings:Ledger (environment variable ConnectionStrings__Ledger).");
    options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<LedgerService>();
builder.Services.AddScoped<EventLog>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<SettlementRunner>();

// Webhooks are delivered by the `webhooks deliver` command, not by this process.
builder.Services.AddOptions<WebhookOptions>()
    .Bind(builder.Configuration.GetSection("Webhooks"))
    .Validate(
        options => options.PollInterval > TimeSpan.Zero && options.Timeout > TimeSpan.Zero && options.PauseAfterFailures >= 1 && options.MaxEventsPerTurn >= 1,
        "Webhooks: PollInterval and Timeout must be more than zero, and PauseAfterFailures and MaxEventsPerTurn at least 1.")
    .Validate(
        options => options.Lease >= options.Timeout * 2,
        "Webhooks: Lease must be at least twice Timeout, or a worker waiting on a slow receiver loses its subscription to another worker.");
builder.Services.AddScoped<WebhookRegistry>();
builder.Services.AddScoped<WebhookDispatcher>();
builder.Services.AddSingleton<WebhookWorker>();
builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName)
    .ConfigureHttpClient(client =>
    {
        // The dispatcher enforces its own time limit per request.
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NeonLedger-Webhooks/1");
    })

    // A redirect is not followed: the subscription names the address, and a receiver that
    // answers 3xx has not accepted the event.
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IdempotentExecutor>();
builder.Services.AddScoped<IntegrityCheck>();
builder.Services.AddScoped<KeyIssuer>();
builder.Services.AddScoped<CurrentCaller>();
builder.Services.AddHttpContextAccessor();

// Every endpoint needs an API key unless it is marked as open, and a write needs a key that may write.
builder.Services.AddAuthentication(ApiKeyAuthentication.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthentication>(ApiKeyAuthentication.SchemeName, null);
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(ApiKeyAuthentication.Policy);

// Which web pages may call this service from a browser. None, unless configured. A page
// still needs an API key; this decides whether the browser lets it try.
var browserOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(browserOrigins)
    .WithMethods(HttpMethods.Get, HttpMethods.Post)
    .WithHeaders("Content-Type", "Authorization", Idempotent.KeyHeader)
    .WithExposedHeaders(Idempotent.ReplayedHeader, "Location")));

// A request that cannot be read is the caller's mistake in every environment. The default
// in Development is to throw, which turns it into a 500.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));

var command = AdminCommands.Handles(args);
if (command)
{
    // A command prints its own result. On an empty database EF also logs its failed probe
    // for the history table as an error before creating it; a migration that really fails throws.
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);

    // The worker reports each delivery itself. The HTTP client would add four lines per
    // request, with the full address in each.
    builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
}

var app = builder.Build();

// `dotnet run -- migrate`, `-- keys ...` and the rest run in place of the server.
// The server never migrates on its own.
if (command)
{
    // Ctrl+C and a stop from the process manager end `webhooks deliver` between requests.
    using var stopping = new CancellationTokenSource();
    void Stop(PosixSignalContext context)
    {
        context.Cancel = true;
        stopping.Cancel();
    }

    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    try
    {
        Environment.ExitCode = await AdminCommands.RunAsync(args, app.Services, Console.Out, stopping.Token);
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
        Environment.ExitCode = 130;
    }

    return;
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi().AllowAnonymous();
app.MapGet("/health", async (LedgerDbContext db, CancellationToken cancellationToken) =>
        await db.Database.CanConnectAsync(cancellationToken)
            ? Results.Ok(new { status = "ok" })
            : Results.Json(new { status = "database_unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable))
    .AllowAnonymous()
    .ExcludeFromDescription();
app.MapGet("/v1/integrity", async (IntegrityCheck check, CurrentCaller caller, CancellationToken cancellationToken) =>
        Results.Ok(await check.RunAsync(caller.Id, cancellationToken)))
    .WithTags("Operations")
    .Produces<IntegrityReport>();
app.MapAccountEndpoints();
app.MapTransactionEndpoints();
app.MapPaymentEndpoints();
app.MapSettlementEndpoints();
app.MapEventEndpoints();

await app.RunAsync();
