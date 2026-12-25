namespace Vulthil.Messaging.Inbox;

/// <summary>
/// Configuration options for the idempotent-receiver (inbox) consume filter.
/// </summary>
public sealed class InboxOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether a delivery with no resolvable idempotency key is rejected.
    /// When <see langword="true"/> (the default), such a delivery throws <see cref="MissingIdempotencyKeyException"/>
    /// so it cannot bypass the guard silently. When <see langword="false"/>, the delivery is processed without
    /// deduplication.
    /// </summary>
    public bool RejectMessagesWithoutKey { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a shared marker still marks a delivery as a duplicate. A shared marker
    /// holds the idempotency key alone, as versions before 2.2 record it, so it counts for every consumer and every
    /// message type that uses the key. When <see langword="true"/> (the default), the guard looks for a shared marker
    /// before it runs the consumer, so a message that an older version processed does not run again. Set it to
    /// <see langword="false"/> when no such marker is left, which saves one lookup per delivery, or when a shared marker
    /// must not block another consumer or message type with the same key. Default: <see langword="true"/>.
    /// </summary>
    public bool HonorSharedMarkers { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether inbox metrics (the <c>vulthil.inbox.*</c> counters on the
    /// <see cref="InboxTelemetry.MeterName"/> meter) are auto-registered with OpenTelemetry. Default: <see langword="true"/>.
    /// </summary>
    public bool EnableMetrics { get; set; } = true;

    /// <summary>
    /// Gets the retention sweep configuration. Set <see cref="InboxRetentionOptions.Enabled"/> to periodically
    /// delete idempotency markers older than <see cref="InboxRetentionOptions.RetentionPeriod"/>.
    /// </summary>
    public InboxRetentionOptions Retention { get; } = new();
}
