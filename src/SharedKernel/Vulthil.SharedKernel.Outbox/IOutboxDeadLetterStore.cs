namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// An <see cref="IOutboxStore"/> that can make dead-lettered rows pending again for <see cref="IOutboxDeadLetterReplayer"/>.
/// The EF Core outbox store implements this. Application code calls the replayer, which also wakes the relay.
/// </summary>
public interface IOutboxDeadLetterStore
{
    /// <summary>
    /// Makes up to <paramref name="batchSize"/> dead-lettered rows pending again, oldest first: <c>FailedOnUtc</c> becomes
    /// <see langword="null"/> and <c>RetryCount</c> becomes 0.
    /// </summary>
    /// <param name="deadLetteredUntilUtc">
    /// Only a row whose <c>FailedOnUtc</c> is not later than this is changed. The caller passes the time it started, so a
    /// row that is dead-lettered again in the meantime is not changed again.
    /// </param>
    /// <param name="batchSize">The maximum number of rows to change in this call.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The number of rows changed; 0 when no such row is left.</returns>
    Task<int> ResetDeadLetteredAsync(DateTimeOffset deadLetteredUntilUtc, int batchSize, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the dead-lettered rows with the given ids pending again: <c>FailedOnUtc</c> becomes <see langword="null"/> and
    /// <c>RetryCount</c> becomes 0. A row that is not dead-lettered is not changed.
    /// </summary>
    /// <param name="messageIds">The ids of the rows. The caller keeps the number small enough for one statement.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The number of rows changed.</returns>
    Task<int> ResetDeadLetteredAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);
}
