using Microsoft.EntityFrameworkCore;
using NeonLedger.Access;
using NeonLedger.Data;
using NeonLedger.Ledger;
using NeonLedger.Payments;
using NeonLedger.Webhooks;

namespace NeonLedger;

/// <summary>
/// What the program does when it is run with a command in place of serving requests:
/// <c>migrate</c>, <c>settle</c>, <c>integrity</c>, <c>keys</c> and <c>webhooks</c>. Each runs once and exits,
/// except <c>webhooks deliver</c>, which runs until it is stopped.
///
/// Keys and webhook subscriptions are managed here and not over HTTP. Whoever can run the
/// program against the database already has more access than any key could grant, so there
/// is no question of who may issue the first one. And a subscription tells the ledger to
/// make requests to an address, which is not a thing to let any caller with a key decide.
///
/// This is also the only place the whole ledger can be acted on at once. Over HTTP a caller
/// reaches its own accounts and nothing else; <c>settle</c> and <c>integrity</c> here cover
/// every caller's.
/// </summary>
public static class AdminCommands
{
    private const string Usage = """
        Commands:
          migrate                                        Apply pending database migrations.
          settle [--as-of <yyyy-mm-dd>]                  Settle every caller's payments that are due. For a scheduler.
          integrity                                      Check every account's balance and holds against their sources.
          keys create <caller> [--read-only] [--quiet]   Issue an API key. The key is printed once.
          keys list                                      List keys by caller. Secrets are not stored.
          keys revoke <key-id>                           Stop a key working, from the next request on.
          webhooks add <url> [--caller <name>] [--events <a,b>] [--from-start] [--quiet]
                                                         Send events to a URL: one caller's, or everyone's. The signing
                                                         secret is printed once.
          webhooks list                                  List subscriptions and how delivery is going.
          webhooks attempts <id>                         Show the latest delivery attempts for a subscription.
          webhooks pause | resume | remove <id>          Stop delivering, start again where it stopped, or stop for good.
          webhooks deliver [--once]                      Deliver events until stopped. With --once, until none is waiting.
        """;

    public static bool Handles(string[] args) => args is ["migrate" or "settle" or "integrity" or "keys" or "webhooks", ..];

    /// <summary>
    /// Runs the command and returns the process exit code: 0, 1 for a settlement run that
    /// left a batch unsettled, an integrity check that found a mismatch or a
    /// <c>deliver --once</c> that could not deliver something, or 2 for a command that made no sense.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, IServiceProvider services, TextWriter output, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var keys = scope.ServiceProvider.GetRequiredService<KeyIssuer>();

        switch (args)
        {
            case ["migrate"]:
                var database = scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database;
                var before = (await database.GetAppliedMigrationsAsync(cancellationToken)).Count();
                await database.MigrateAsync(cancellationToken);
                var applied = (await database.GetAppliedMigrationsAsync(cancellationToken)).Count() - before;
                await output.WriteLineAsync(applied == 0 ? "Database is up to date." : $"Applied {applied} migration(s).");
                return 0;

            case ["settle"]:
                return await SettleAsync(scope.ServiceProvider, asOf: null, output, cancellationToken);

            case ["settle", "--as-of", var text]:
                if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", out var asOf))
                {
                    await output.WriteLineAsync("--as-of takes a date such as 2026-11-28.");
                    return 2;
                }

                return await SettleAsync(scope.ServiceProvider, asOf, output, cancellationToken);

            case ["integrity"]:
                var report = await scope.ServiceProvider.GetRequiredService<IntegrityCheck>().RunAsync(ownerId: null, cancellationToken);
                foreach (var mismatch in report.Mismatches)
                {
                    await output.WriteLineAsync($"Account {mismatch.AccountId}: balance is {mismatch.StoredBalance}, its entries add up to {mismatch.BalanceFromEntries}.");
                }

                foreach (var mismatch in report.HoldMismatches)
                {
                    await output.WriteLineAsync($"Account {mismatch.AccountId}: {mismatch.StoredHeld} is held, its pending payments add up to {mismatch.HeldFromPayments}.");
                }

                if (report.DebitsMinusCredits != 0)
                {
                    await output.WriteLineAsync($"Across every entry, debits minus credits is {report.DebitsMinusCredits}. It should be 0.");
                }

                await output.WriteLineAsync(report.Consistent
                    ? $"Consistent: {report.AccountsChecked} account(s), every balance and hold matches its source."
                    : $"Not consistent: {report.AccountsChecked} account(s) checked.");
                return report.Consistent ? 0 : 1;

            case ["keys", "create", var name, .. var options] when options.All(o => o is "--read-only" or "--quiet"):
                var callerName = name.Trim();
                if (callerName.Length is 0 or > Caller.MaxNameLength || callerName.StartsWith('-'))
                {
                    await output.WriteLineAsync($"A caller name is 1 to {Caller.MaxNameLength} characters, such as billing-service.");
                    return 2;
                }

                var access = options.Contains("--read-only") ? AccessLevel.Read : AccessLevel.Write;
                var issued = await keys.CreateAsync(callerName, access, cancellationToken);
                if (options.Contains("--quiet"))
                {
                    await output.WriteLineAsync(issued.Token);
                    return 0;
                }

                await output.WriteLineAsync($"Key {issued.KeyId} for caller \"{issued.CallerName}\" ({Describe(issued.Access)}):");
                await output.WriteLineAsync();
                await output.WriteLineAsync($"  {issued.Token}");
                await output.WriteLineAsync();
                await output.WriteLineAsync("This is the only time it is shown. The ledger keeps a hash of it, not the key.");
                return 0;

            case ["keys", "list"]:
                var listed = await keys.ListAsync(cancellationToken);
                if (listed.Count == 0)
                {
                    await output.WriteLineAsync("No keys. Create one with: keys create <caller>");
                    return 0;
                }

                foreach (var key in listed)
                {
                    var state = key.RevokedAt is { } revoked ? $"revoked {revoked:u}" : "active";
                    await output.WriteLineAsync($"{key.KeyId}  {key.CallerName,-24}  {Describe(key.Access),-14}  created {key.CreatedAt:u}  {state}");
                }

                return 0;

            case ["keys", "revoke", var keyId]:
                if (await keys.RevokeAsync(keyId, cancellationToken))
                {
                    await output.WriteLineAsync($"Key {keyId} is revoked.");
                    return 0;
                }

                await output.WriteLineAsync($"There is no key {keyId}. `keys list` shows the ids.");
                return 2;

            case ["webhooks", .. var rest]:
                return await WebhooksAsync(rest, scope.ServiceProvider, output, cancellationToken);

            default:
                await output.WriteLineAsync(Usage);
                return 2;
        }
    }

    private static async Task<int> WebhooksAsync(string[] args, IServiceProvider services, TextWriter output, CancellationToken cancellationToken)
    {
        var registry = services.GetRequiredService<WebhookRegistry>();
        switch (args)
        {
            case ["add", var url, .. var options]:
                return await AddWebhookAsync(registry, url, options, output, cancellationToken);

            case ["list"]:
                var subscriptions = await registry.ListAsync(cancellationToken);
                if (subscriptions.Count == 0)
                {
                    await output.WriteLineAsync("No subscriptions. Add one with: webhooks add <url>");
                    return 0;
                }

                var callers = await registry.CallerNamesAsync(cancellationToken);
                foreach (var subscription in subscriptions)
                {
                    var types = subscription.EventTypes is null ? "all events" : string.Join(",", subscription.EventTypes);
                    if (subscription.CallerId is { } only)
                    {
                        types += $" of {callers[only]}";
                    }

                    var waiting = await registry.WaitingAsync(subscription, cancellationToken);
                    var behind = waiting == 0 ? "caught up" : $"{waiting} event(s) behind";
                    await output.WriteLineAsync($"{subscription.Id}  {Describe(subscription.Status),-6}  {subscription.Url}  ({types})  {behind}");
                    if (subscription.LastError is { } error)
                    {
                        var next = subscription.Status == WebhookStatus.Active ? $" Next attempt at {subscription.NextAttemptAt:u}." : string.Empty;
                        await output.WriteLineAsync($"    {subscription.ConsecutiveFailures} failure(s) in a row. {error}{next}");
                    }
                }

                return 0;

            case ["attempts", var text] when Guid.TryParse(text, out var id):
                var attempts = await registry.RecentAttemptsAsync(id, 20, cancellationToken);
                if (attempts.Count == 0)
                {
                    await output.WriteLineAsync($"Nothing has been sent to {id}.");
                    return 0;
                }

                foreach (var attempt in attempts)
                {
                    var outcome = attempt.Succeeded ? $"delivered ({attempt.StatusCode})" : attempt.Error;
                    await output.WriteLineAsync($"{attempt.AttemptedAt:u}  {attempt.EventType,-20}  {attempt.EventTxid}-{attempt.EventId}  {attempt.DurationMs} ms  {outcome}");
                }

                return 0;

            case ["pause", var text] when Guid.TryParse(text, out var id):
                return await ChangeWebhookAsync(registry, id, (s, _) => s.Pause(), "is paused. It keeps its place in the feed.", output, cancellationToken);

            case ["resume", var text] when Guid.TryParse(text, out var id):
                return await ChangeWebhookAsync(registry, id, (s, now) => s.Resume(now), "is active.", output, cancellationToken);

            case ["remove", var text] when Guid.TryParse(text, out var id):
                return await ChangeWebhookAsync(registry, id, (s, _) => s.Remove(), "is removed.", output, cancellationToken);

            case ["deliver"] or ["deliver", "--once"]:
                var once = args.Length == 2;
                if (!once)
                {
                    await output.WriteLineAsync("Delivering webhooks. Ctrl+C stops it.");
                }

                try
                {
                    var clean = await services.GetRequiredService<WebhookWorker>().RunAsync(output, once, cancellationToken);
                    return clean ? 0 : 1;
                }
                catch (OperationCanceledException) when (!once && cancellationToken.IsCancellationRequested)
                {
                    // Being stopped is how this command ends.
                    await output.WriteLineAsync("Stopped.");
                    return 0;
                }

            default:
                await output.WriteLineAsync(Usage);
                return 2;
        }
    }

    private static async Task<int> AddWebhookAsync(WebhookRegistry registry, string url, string[] options, TextWriter output, CancellationToken cancellationToken)
    {
        string[]? types = null;
        string? callerName = null;
        var fromStart = false;
        var quiet = false;
        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--from-start":
                    fromStart = true;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                case "--caller" when i + 1 < options.Length:
                    callerName = options[++i];
                    break;
                case "--events" when i + 1 < options.Length:
                    types = [.. options[++i].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct()];
                    break;
                default:
                    await output.WriteLineAsync(Usage);
                    return 2;
            }
        }

        if (WebhookRegistry.WhyNot(url) is { } reason)
        {
            await output.WriteLineAsync(reason);
            return 2;
        }

        if (types is not null && (types.Length == 0 || WebhookRegistry.Unknown(types) is { Count: > 0 }))
        {
            await output.WriteLineAsync($"--events takes event types separated by commas. The ledger emits: {string.Join(", ", WebhookRegistry.KnownTypes)}.");
            return 2;
        }

        Guid? callerId = null;
        if (callerName is not null)
        {
            callerId = await registry.FindCallerAsync(callerName, cancellationToken);
            if (callerId is null)
            {
                await output.WriteLineAsync($"There is no caller named {callerName}. `keys list` shows the callers that have keys.");
                return 2;
            }
        }

        var added = await registry.AddAsync(url, types, callerId, fromStart, cancellationToken);
        if (quiet)
        {
            await output.WriteLineAsync(added.Secret);
            return 0;
        }

        var what = types is null ? "every event" : string.Join(", ", types);
        if (callerName is not null)
        {
            what += $" of {callerName}";
        }

        await output.WriteLineAsync($"Subscription {added.Id}: {what} to {added.Url}, {(fromStart ? "from the first event" : "from now on")}.");
        await output.WriteLineAsync("Deliveries are signed with this secret:");
        await output.WriteLineAsync();
        await output.WriteLineAsync($"  {added.Secret}");
        await output.WriteLineAsync();
        await output.WriteLineAsync("This is the only time it is shown. Nothing is sent until `webhooks deliver` is running.");
        return 0;
    }

    private static async Task<int> ChangeWebhookAsync(
        WebhookRegistry registry,
        Guid id,
        Action<WebhookSubscription, DateTimeOffset> change,
        string outcome,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        if (await registry.ChangeAsync(id, change, cancellationToken))
        {
            await output.WriteLineAsync($"Subscription {id} {outcome}");
            return 0;
        }

        await output.WriteLineAsync($"There is no subscription {id}. `webhooks list` shows the ids.");
        return 2;
    }

    private static string Describe(WebhookStatus status) => status == WebhookStatus.Active ? "active" : "paused";

    private static async Task<int> SettleAsync(IServiceProvider services, DateOnly? asOf, TextWriter output, CancellationToken cancellationToken)
    {
        var result = await services.GetRequiredService<SettlementRunner>().RunAsync(ownerId: null, asOf, cancellationToken);
        await output.WriteLineAsync(
            $"Settled {result.PaymentsSettled} payment(s) effective on or before {result.AsOf:yyyy-MM-dd}, in {result.Batches.Count} batch(es).");
        foreach (var failure in result.Failed)
        {
            await output.WriteLineAsync($"Not settled, still pending: payments to {failure.DestinationAccountId} ({failure.Code}). {failure.Detail}");
        }

        return result.Failed.Count == 0 ? 0 : 1;
    }

    private static string Describe(AccessLevel access) => access == AccessLevel.Write ? "read and write" : "read only";
}
