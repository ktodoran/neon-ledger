namespace NeonLedger.Webhooks;

/// <summary>Settings for the delivery worker, under <c>Webhooks</c> in configuration.</summary>
public sealed class WebhookOptions
{
    /// <summary>How long the worker waits between looks at the feed when there is nothing to send.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a receiver has to answer.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a worker may hold a subscription without reporting progress.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Failures in a row before a subscription is paused for a person to look at.</summary>
    public int PauseAfterFailures { get; set; } = 20;

    /// <summary>The most events sent to one subscription before the worker moves to the next.</summary>
    public int MaxEventsPerTurn { get; set; } = 100;
}
