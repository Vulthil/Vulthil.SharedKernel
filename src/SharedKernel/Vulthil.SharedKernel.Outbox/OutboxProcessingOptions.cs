namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Configuration options for the outbox background processing service.
/// </summary>
public sealed class OutboxProcessingOptions
{
    /// <summary>
    /// Gets or sets the base wait between outbox processing cycles. It must be between 1 and 100 seconds. Default is
    /// 2 seconds.
    /// </summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Gets or sets the maximum back-off wait: the wait doubles up to this value after a cycle that relays nothing
    /// (no pending message, or every claimed message failed) and after a cycle that faults. It must be between 1 and
    /// 300 seconds, and at least <see cref="PollingInterval"/>. Default is 60 seconds.
    /// </summary>
    public TimeSpan MaxPollingInterval { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Gets the maximum number of outbox messages to process per cycle. Default is 10.
    /// </summary>
    public int BatchSize { get; set; } = 10;
    /// <summary>
    /// Gets the maximum number of delivery attempts before a message is dead-lettered — its <c>FailedOnUtc</c>
    /// is set and it is no longer relayed. Default is 3. When you lower it, a pending message that already failed that
    /// many times gets one more attempt, and is dead-lettered when that attempt fails.
    /// </summary>
    public int MaxRetries { get; set; } = 3;
    /// <summary>
    /// Gets a value indicating whether messages within a batch should be published in parallel.
    /// When enabled, each message is dispatched in its own dependency-injection scope so handlers do not share the
    /// relay's <c>DbContext</c>, and concurrency is bounded by <see cref="MaxDegreeOfParallelism"/>.
    /// </summary>
    public bool EnableParallelPublishing { get; set; }
    /// <summary>
    /// Gets the maximum number of messages dispatched concurrently when <see cref="EnableParallelPublishing"/> is
    /// enabled. Default is 4. Ignored when parallel publishing is disabled.
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// Gets or sets a value indicating whether Trace Identifiers should be included when publishing outbox messages.
    /// <br />
    /// This allows the originating action that persisted the outbox message to act as an owner for the resulting scope,
    /// even after the outbox delay
    /// <br/>
    /// Default: <see langword="true"/>
    /// </summary>
    public bool EnableTracing { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether outbox relay metrics (the <c>vulthil.outbox.*</c> counters on the
    /// <see cref="OutboxTelemetry.MeterName"/> meter) are auto-registered with OpenTelemetry. Default: <see langword="true"/>.
    /// </summary>
    public bool EnableMetrics { get; set; } = true;

    /// <summary>
    /// Gets the retention sweep configuration. Set <see cref="OutboxRetentionOptions.Enabled"/> to periodically
    /// delete processed rows older than <see cref="OutboxRetentionOptions.RetentionPeriod"/> and dead-lettered rows
    /// older than <see cref="OutboxRetentionOptions.DeadLetterRetentionPeriod"/> (or the same period when it is not set).
    /// </summary>
    public OutboxRetentionOptions Retention { get; } = new();
}
