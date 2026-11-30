using System.Security.Cryptography;
using NeonLedger.Domain;
using NeonLedger.Events;

namespace NeonLedger.Webhooks;

public enum WebhookStatus
{
    /// <summary>Being delivered to.</summary>
    Active,

    /// <summary>Stopped, by a person or after too many failures in a row. Keeps its place in the feed.</summary>
    Paused,

    /// <summary>Gone for good. Kept as a row so its attempts still mean something.</summary>
    Removed,
}

/// <summary>
/// Somewhere events are sent. A subscription is a reader of the event feed that the ledger
/// runs on the subscriber's behalf: it keeps a cursor, and it is sent the events after that
/// cursor, in feed order, one at a time. An event that cannot be delivered holds the ones
/// behind it until it can.
/// </summary>
public sealed class WebhookSubscription
{
    public const int MaxUrlLength = 2048;
    public const int MaxErrorLength = 500;

    /// <summary>How long to wait after each failure in a row. The last one repeats.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1),
    ];

    private WebhookSubscription()
    {
    }

    public Guid Id { get; private set; }

    public string Url { get; private set; } = string.Empty;

    /// <summary>
    /// What deliveries are signed with. Stored as it is, because signing needs the secret
    /// itself and a hash of it would not do.
    /// </summary>
    public string Secret { get; private set; } = string.Empty;

    /// <summary>The event types it wants. Null means all of them.</summary>
    public string[]? EventTypes { get; private set; }

    /// <summary>The caller whose events it carries. Null means every caller's, for an operator's own subscriber.</summary>
    public Guid? CallerId { get; private set; }

    public WebhookStatus Status { get; private set; }

    /// <summary>The last event dealt with: delivered, or passed over as a type it does not want.</summary>
    public long CursorTxid { get; private set; }

    public long CursorId { get; private set; }

    public int ConsecutiveFailures { get; private set; }

    /// <summary>Not before this. Now, unless it is waiting out a failure.</summary>
    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>What went wrong last time, if the last attempt failed.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Set while a worker is delivering to it. A worker that dies leaves a lease that
    /// runs out, and another worker carries on from the cursor.
    /// </summary>
    public DateTimeOffset? LeaseUntil { get; private set; }

    /// <summary>
    /// Changes every time a worker takes the lease. A worker whose lease was taken over
    /// finds its updates refused, so it cannot move the cursor back.
    /// </summary>
    public Guid LeaseId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public EventCursor Cursor => new(CursorTxid, CursorId);

    public static WebhookSubscription Create(string url, string[]? eventTypes, Guid? callerId, EventCursor startAfter, DateTimeOffset now)
    {
        var at = Timestamps.ToStoredPrecision(now);
        return new WebhookSubscription
        {
            Id = Guid.CreateVersion7(now),
            Url = url,
            Secret = $"whsec_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}",
            EventTypes = eventTypes,
            CallerId = callerId,
            Status = WebhookStatus.Active,
            CursorTxid = startAfter.Txid,
            CursorId = startAfter.Id,
            NextAttemptAt = at,
            CreatedAt = at,
        };
    }

    public bool Wants(string eventType) => EventTypes is null || EventTypes.Contains(eventType);

    /// <summary>Moves past an event: it was delivered, or it is a type this subscription does not want.</summary>
    public void MovePast(EventCursor cursor)
    {
        CursorTxid = cursor.Txid;
        CursorId = cursor.Id;
    }

    public void Delivered(EventCursor cursor, DateTimeOffset now, TimeSpan lease)
    {
        MovePast(cursor);
        ConsecutiveFailures = 0;
        LastError = null;
        LeaseUntil = Timestamps.ToStoredPrecision(now + lease);
    }

    /// <summary>
    /// Records a failed attempt and gives up the lease. The cursor stays where it is, so
    /// the same event is tried again, and after <paramref name="pauseAfter"/> failures in
    /// a row the subscription stops until a person resumes it.
    /// </summary>
    public void Failed(string error, DateTimeOffset now, int pauseAfter)
    {
        ConsecutiveFailures++;
        LastError = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        NextAttemptAt = Timestamps.ToStoredPrecision(now + Backoff[Math.Min(ConsecutiveFailures, Backoff.Count) - 1]);
        LeaseUntil = null;
        if (ConsecutiveFailures >= pauseAfter)
        {
            Status = WebhookStatus.Paused;
        }
    }

    /// <summary>Keeps the lease while a turn goes on, and saves the events passed over so far.</summary>
    public void StillWorking(DateTimeOffset now, TimeSpan lease) => LeaseUntil = Timestamps.ToStoredPrecision(now + lease);

    /// <summary>Gives up the lease at the end of a turn that did not fail.</summary>
    public void Release() => LeaseUntil = null;

    /// <summary>Stops delivery. A worker in the middle of a turn is cut off after the request it is on.</summary>
    public void Pause()
    {
        if (Status == WebhookStatus.Active)
        {
            Status = WebhookStatus.Paused;
            TakeFromWorker();
        }
    }

    /// <summary>Starts delivering again, at once, from where it stopped.</summary>
    public void Resume(DateTimeOffset now)
    {
        if (Status == WebhookStatus.Paused)
        {
            Status = WebhookStatus.Active;
            ConsecutiveFailures = 0;
            LastError = null;
            NextAttemptAt = Timestamps.ToStoredPrecision(now);
        }
    }

    /// <summary>Stops it for good and forgets its secret.</summary>
    public void Remove()
    {
        Status = WebhookStatus.Removed;
        Secret = string.Empty;
        TakeFromWorker();
    }

    /// <summary>
    /// Ends whatever lease is held. The worker holding it finds its next save refused, the
    /// same way it would if another worker had taken over, and stops.
    /// </summary>
    private void TakeFromWorker()
    {
        LeaseId = Guid.NewGuid();
        LeaseUntil = null;
    }
}

/// <summary>One try at delivering one event to one subscription, and how it went.</summary>
public sealed class WebhookAttempt
{
    private WebhookAttempt()
    {
    }

    public long Id { get; private set; }

    public Guid SubscriptionId { get; private set; }

    public long EventTxid { get; private set; }

    public long EventId { get; private set; }

    public string EventType { get; private set; } = string.Empty;

    /// <summary>The response status, or null if there was no response.</summary>
    public int? StatusCode { get; private set; }

    public string? Error { get; private set; }

    public int DurationMs { get; private set; }

    public DateTimeOffset AttemptedAt { get; private set; }

    public bool Succeeded => Error is null;

    public static WebhookAttempt Record(WebhookSubscription subscription, StoredEvent sent, int? statusCode, string? error, TimeSpan took, DateTimeOffset now) =>
        new()
        {
            SubscriptionId = subscription.Id,
            EventTxid = sent.Txid,
            EventId = sent.Id,
            EventType = sent.Type,
            StatusCode = statusCode,
            Error = error is { Length: > WebhookSubscription.MaxErrorLength } ? error[..WebhookSubscription.MaxErrorLength] : error,
            DurationMs = (int)Math.Min(took.TotalMilliseconds, int.MaxValue),
            AttemptedAt = Timestamps.ToStoredPrecision(now),
        };
}
