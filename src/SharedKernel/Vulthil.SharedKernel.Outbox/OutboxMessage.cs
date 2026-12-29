namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Represents a serialized message stored for reliable outbox-based delivery. Its <see cref="Destination"/> tells where the
/// relay delivers it, for example to the domain event handlers or to the message broker.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>
    /// Gets the unique identifier for this outbox message, generated as a version-7 UUID so the relay can use it as a
    /// stable tie-breaker when ordering messages with the same <see cref="OccurredOnUtc"/>. The tie-breaker is
    /// time-ordered when the database compares the first bytes of the identifier first; SQL Server compares the last
    /// bytes first.
    /// </summary>
    public Guid Id { get; init; } = Guid.CreateVersion7();
    /// <summary>
    /// Gets the fully-qualified type name of the serialized message.
    /// </summary>
    public required string Type { get; init; }
    /// <summary>
    /// Gets the JSON-serialized message content.
    /// </summary>
    public required string Content { get; init; }
    /// <summary>
    /// Gets the UTC timestamp when the message was captured.
    /// </summary>
    public DateTimeOffset OccurredOnUtc { get; init; }
    /// <summary>
    /// Gets or sets the UTC timestamp when the message was successfully processed, or <see langword="null"/> if pending
    /// or dead-lettered.
    /// </summary>
    public DateTimeOffset? ProcessedOnUtc { get; set; }
    /// <summary>
    /// Gets or sets the UTC timestamp when the message was dead-lettered after exhausting its retries, or
    /// <see langword="null"/> if it has not permanently failed. A dead-lettered message is not relayed again until
    /// <see cref="IOutboxDeadLetterReplayer"/> makes it pending, and is distinct from a successfully processed one
    /// (<see cref="ProcessedOnUtc"/>); inspect <see cref="Error"/> for the last failure.
    /// </summary>
    public DateTimeOffset? FailedOnUtc { get; set; }
    /// <summary>
    /// Gets or sets the number of failed delivery attempts of this message. A replay with
    /// <see cref="IOutboxDeadLetterReplayer"/> sets it back to 0.
    /// </summary>
    public int RetryCount { get; set; }
    /// <summary>
    /// Gets or sets the error message from the last failed delivery attempt, or <see langword="null"/> if no failures.
    /// </summary>
    public string? Error { get; set; }
    /// <summary>
    /// Activity TraceParent, for distributed tracing correlation.
    /// </summary>
    public string? TraceParent { get; init; }
    /// <summary>
    /// Activity TraceState, for distributed tracing correlation.
    /// </summary>
    public string? TraceState { get; init; }
    /// <summary>
    /// Gets the sink this message is relayed to (in-process domain event, broker publish, or broker send). Defaults
    /// to <see cref="OutboxDestination.DomainEvent"/>.
    /// </summary>
    public OutboxDestination Destination { get; init; }
    /// <summary>
    /// Gets optional destination-specific metadata serialized as JSON (e.g. the broker message id, correlation,
    /// headers, and destination address for bus-publish rows). <see langword="null"/> for domain-event rows.
    /// </summary>
    public string? Metadata { get; init; }
}
