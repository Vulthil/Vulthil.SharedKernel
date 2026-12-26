using System.ComponentModel.DataAnnotations;

namespace Vulthil.Messaging.Inbox.EntityFrameworkCore;

/// <summary>
/// A persisted idempotency marker recording that one consumer has processed a message with a given key. Used by both the
/// relational and Cosmos idempotency stores.
/// </summary>
/// <remarks>
/// The entity is valid by convention alone: <see cref="MessageId"/> is annotated as the bounded primary key, so a
/// context that exposes the set without calling a store package's <c>Apply*Inbox</c> extension still builds a
/// working model. The extensions add the provider-specific layout on top (for Cosmos, the dedicated container and
/// partition key).
/// </remarks>
public sealed record InboxMessage
{
    /// <summary>
    /// Gets the key of the marker, which is the primary key. The inbox guard builds it from a hash of the consumer and
    /// message types, a colon, and the idempotency key of the message; a key that is too long for the column is stored as
    /// one hash. A shared marker holds the idempotency key alone.
    /// </summary>
    [Key]
    [MaxLength(256)]
    public required string MessageId { get; init; }

    /// <summary>
    /// Gets the UTC timestamp at which the message was processed.
    /// </summary>
    public DateTimeOffset ProcessedOnUtc { get; init; }
}
