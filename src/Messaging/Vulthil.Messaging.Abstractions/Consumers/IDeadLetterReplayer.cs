namespace Vulthil.Messaging.Abstractions.Consumers;

/// <summary>
/// Sends the messages of a queue's dead-letter queue to that queue again. A message goes to the dead-letter queue when a
/// consumer failed for good or when the queue could not process it. Call the replayer after you fixed the cause, for
/// example from an admin endpoint or a job. The transport registers it as a singleton.
/// </summary>
public interface IDeadLetterReplayer
{
    /// <summary>
    /// Sends the dead-lettered messages of <paramref name="queueName"/> to that queue again, oldest first, and removes
    /// each one from the dead-letter queue after the transport has accepted it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A replayed message starts as a new delivery: every consumer of the queue runs, also a consumer that completed the
    /// message before, and each one gets its full retry budget again. To skip the consumers that completed it, turn on
    /// the inbox (<c>AddIdempotentInbox</c>).
    /// </para>
    /// <para>
    /// One call handles at most the messages that are in the dead-letter queue when it starts, so it ends also when a
    /// replayed message fails again and comes back. When two queues share a dead-letter queue, the call replays only the
    /// messages of <paramref name="queueName"/> and leaves the others there.
    /// </para>
    /// <para>
    /// A call that ends early (a cancellation, a lost connection, a stopped process) loses no message. It can send one
    /// message again that it already sent, so consumers must accept a duplicate, as for every other delivery.
    /// </para>
    /// </remarks>
    /// <param name="queueName">The name of a queue that this application consumes, not the name of its dead-letter queue.</param>
    /// <param name="maximum">The maximum number of messages to send again, or <see langword="null"/> for all of them.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The number of messages that were sent again.</returns>
    /// <exception cref="ArgumentException">This application does not consume a queue with the name <paramref name="queueName"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximum"/> is zero or less.</exception>
    /// <exception cref="InvalidOperationException">The queue has no dead-letter queue (<c>UseDeadLetterQueue</c>).</exception>
    Task<int> ReplayAsync(string queueName, int? maximum = null, CancellationToken cancellationToken = default);
}
