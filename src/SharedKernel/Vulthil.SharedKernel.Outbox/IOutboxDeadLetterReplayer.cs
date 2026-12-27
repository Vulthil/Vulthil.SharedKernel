namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Makes dead-lettered outbox messages pending again, so the relay sends them again. The relay dead-letters a message when
/// it has used up its attempts (<see cref="OutboxProcessingOptions.MaxRetries"/>). Call the replayer after you fixed the
/// cause, for example from an admin endpoint or a job. The outbox engine registers it as a singleton.
/// </summary>
/// <remarks>
/// <para>
/// A replayed message gets its full number of attempts again. It keeps its id, and a bus message keeps its broker message
/// id, so a consumer with an inbox still skips a message that it already handled. A domain event runs all of its handlers
/// again.
/// </para>
/// <para>
/// A call works in its own service scope and saves the messages in batches, so it is not part of a transaction that the
/// caller has open. A call that ends early keeps the batches that it saved; call it again for the rest.
/// </para>
/// </remarks>
public interface IOutboxDeadLetterReplayer
{
    /// <summary>
    /// Makes every message pending again that was dead-lettered before this call. A message that fails again during the
    /// call stays dead-lettered, so the call always ends.
    /// </summary>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The number of messages that are pending again.</returns>
    /// <exception cref="NotSupportedException">The registered <see cref="IOutboxStore"/> does not implement <see cref="IOutboxDeadLetterStore"/>.</exception>
    Task<int> ReplayAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the dead-lettered messages with the given ids pending again. An id of a message that does not exist or is not
    /// dead-lettered is ignored.
    /// </summary>
    /// <param name="messageIds">The ids of the outbox messages (<see cref="OutboxMessage.Id"/>), which the relay's error log names.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The number of messages that are pending again.</returns>
    /// <exception cref="NotSupportedException">The registered <see cref="IOutboxStore"/> does not implement <see cref="IOutboxDeadLetterStore"/>.</exception>
    Task<int> ReplayAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default);
}
