using Microsoft.Extensions.Options;

namespace NeonLedger.Webhooks;

/// <summary>
/// The loop behind <c>webhooks deliver</c>: deliver what is waiting, and when nothing is,
/// wait a moment and look again. It holds nothing between passes, so stopping it loses
/// nothing and several can run at once.
/// </summary>
public sealed class WebhookWorker(IServiceScopeFactory scopes, IOptions<WebhookOptions> options, TimeProvider clock)
{
    private static readonly TimeSpan AfterAnError = TimeSpan.FromSeconds(5);

    /// <summary>Runs until cancelled. With <paramref name="once"/>, until nothing is waiting, and returns whether every delivery went through.</summary>
    public async Task<bool> RunAsync(TextWriter output, bool once, CancellationToken cancellationToken)
    {
        // Read once, here, so that settings that make no sense stop the worker instead of
        // being reported as one more failed pass.
        var settings = options.Value;
        var clean = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wait = settings.PollInterval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<WebhookDispatcher>().DeliverDueAsync(cancellationToken);
                clean &= result.Failures.Count == 0;
                await ReportAsync(result, output);
                if (result.Backlog)
                {
                    continue;
                }

                if (once)
                {
                    return clean;
                }

                if (result.Delivered > 0)
                {
                    continue;
                }
            }
            catch (Exception exception) when (!once && exception is not OperationCanceledException)
            {
                // Most likely the database is away. The worker is meant to outlast that.
                await output.WriteLineAsync($"{Stamp()}  A pass failed and will be tried again: {exception.Message}");
                wait = AfterAnError;
            }

            await Task.Delay(wait, clock, cancellationToken);
        }
    }

    private async Task ReportAsync(DispatchResult result, TextWriter output)
    {
        if (result.Delivered > 0)
        {
            await output.WriteLineAsync($"{Stamp()}  Delivered {result.Delivered} event(s).");
        }

        foreach (var failure in result.Failures)
        {
            var then = failure.Paused
                ? $"Paused after {failure.ConsecutiveFailures} failures in a row. `webhooks resume {failure.SubscriptionId}` starts it again."
                : $"Failure {failure.ConsecutiveFailures} in a row. Next attempt at {failure.NextAttemptAt:u}.";
            await output.WriteLineAsync($"{Stamp()}  Not delivered to {failure.Url}: {failure.Error} {then}");
        }
    }

    private string Stamp() => clock.GetUtcNow().ToString("u", System.Globalization.CultureInfo.InvariantCulture);
}
