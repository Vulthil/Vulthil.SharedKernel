using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Default <see cref="IOutboxDeadLetterReplayer"/>: resets the rows batch by batch through the registered store and wakes
/// the relay once at the end.
/// </summary>
/// <remarks>
/// The store runs in a scope of its own. In the caller's scope it would share the caller's <c>DbContext</c>: a store that
/// saves tracked rows would then also save the caller's pending changes, and in an open transaction the relay would wake
/// before the rows are committed.
/// </remarks>
internal sealed partial class OutboxDeadLetterReplayer(
    IServiceScopeFactory scopeFactory,
    IOutboxSignal signal,
    TimeProvider timeProvider,
    ILogger<OutboxDeadLetterReplayer> logger) : IOutboxDeadLetterReplayer
{
    internal const int BatchSize = 500;

    public Task<int> ReplayAllAsync(CancellationToken cancellationToken = default)
    {
        var startedOnUtc = timeProvider.GetUtcNow();
        return ReplayAsync(store => ResetAllAsync(store, startedOnUtc, cancellationToken));
    }

    public Task<int> ReplayAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        return ReplayAsync(store => ResetByIdAsync(store, messageIds, cancellationToken));
    }

    private async Task<int> ReplayAsync(Func<IOutboxDeadLetterStore, IAsyncEnumerable<int>> resetBatches)
    {
        var scope = scopeFactory.CreateAsyncScope();
        await using var _ = scope.ConfigureAwait(false);
        var registeredStore = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var store = registeredStore as IOutboxDeadLetterStore
            ?? throw new NotSupportedException(
                $"The outbox store '{registeredStore.GetType().Name}' cannot replay dead-lettered messages, because it does not " +
                $"implement {nameof(IOutboxDeadLetterStore)}. Implement it on the store, or use the EF Core outbox store.");

        var replayed = 0;
        try
        {
            await foreach (var reset in resetBatches(store).ConfigureAwait(false))
            {
                replayed += reset;
            }
        }
        finally
        {
            if (replayed > 0)
            {
                LogReplayed(logger, replayed);
                signal.Notify();
            }
        }

        return replayed;
    }

    /// <remarks>
    /// The loop ends at a batch that changes nothing, not at one that is not full: when two calls run at the same time, one
    /// can take rows out of the other's batch.
    /// </remarks>
    private static async IAsyncEnumerable<int> ResetAllAsync(
        IOutboxDeadLetterStore store, DateTimeOffset deadLetteredUntilUtc, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int reset;
        do
        {
            reset = await store.ResetDeadLetteredAsync(deadLetteredUntilUtc, BatchSize, cancellationToken).ConfigureAwait(false);
            yield return reset;
        }
        while (reset > 0);
    }

    private static async IAsyncEnumerable<int> ResetByIdAsync(
        IOutboxDeadLetterStore store, IReadOnlyCollection<Guid> messageIds, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var batch in messageIds.Chunk(BatchSize))
        {
            yield return await store.ResetDeadLetteredAsync(batch, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 2300, Level = LogLevel.Information,
        Message = "{MessageCount} dead-lettered outbox messages are pending again")]
    private static partial void LogReplayed(ILogger logger, int messageCount);
}
