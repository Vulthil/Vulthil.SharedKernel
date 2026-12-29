namespace Vulthil.SharedKernel.Outbox.Testing;

/// <summary>
/// Drives one relay unit of a store the way the relay cycle does in sequence — claim a batch of pending messages with any
/// retry count, dispatch each claimed message in turn as a step of the unit, record the outcomes, and record the failure
/// of a step that ended the transaction in a unit of its own — so store tests exercise a store's transactional boundary
/// without the engine. Linked into every test project that tests a store directly.
/// </summary>
internal static class OutboxRelayUnitTestExtensions
{
    /// <summary>
    /// Runs one relay unit and returns the number of messages <paramref name="dispatch"/> delivered.
    /// </summary>
    /// <param name="store">The store under test.</param>
    /// <param name="dispatch">
    /// Delivers one message as a step of the unit; returns <see langword="null"/> on success, or the error to record, or
    /// throws. A returned error or an exception fails the step, so the store undoes it.
    /// </param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <param name="batchSize">The maximum number of messages to claim.</param>
    /// <param name="maxRetries">The retry limit for dead-lettering.</param>
    public static async Task<int> RelayBatchAsync(
        this IOutboxStore store,
        Func<OutboxMessageData, CancellationToken, Task<string?>> dispatch,
        CancellationToken cancellationToken,
        int batchSize = 10,
        int maxRetries = 3)
        => (await store.RelayBatchWithOutcomeAsync(dispatch, cancellationToken, batchSize, maxRetries)).Relayed;

    /// <summary>
    /// Runs one relay unit like <see cref="RelayBatchAsync"/> and returns its outcome, including the messages the store
    /// dead-lettered.
    /// </summary>
    /// <param name="store">The store under test.</param>
    /// <param name="dispatch">
    /// Delivers one message as a step of the unit; returns <see langword="null"/> on success, or the error to record, or
    /// throws. A returned error or an exception fails the step, so the store undoes it.
    /// </param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <param name="batchSize">The maximum number of messages to claim.</param>
    /// <param name="maxRetries">The retry limit for dead-lettering.</param>
    public static async Task<RelayBatchOutcome> RelayBatchWithOutcomeAsync(
        this IOutboxStore store,
        Func<OutboxMessageData, CancellationToken, Task<string?>> dispatch,
        CancellationToken cancellationToken,
        int batchSize = 10,
        int maxRetries = 3)
    {
        OutboxMessageFailure? failureThatEndedTheTransaction = null;
        try
        {
            return await store.RunRelayUnitAsync(
                async (unit, token) =>
                {
                    var batch = await unit.ClaimAsync(batchSize, maxRetries: int.MaxValue, token);
                    if (batch.Count == 0)
                    {
                        return new RelayBatchOutcome(0, []);
                    }

                    var relayedIds = new List<Guid>();
                    var failures = new List<OutboxMessageFailure>();
                    foreach (var message in batch)
                    {
                        try
                        {
                            await unit.RunStepAsync(
                                async stepToken =>
                                {
                                    if (await dispatch(message, stepToken) is { } error)
                                    {
                                        throw new InvalidOperationException(error);
                                    }
                                },
                                token);
                            relayedIds.Add(message.Id);
                        }
                        catch (OutboxTransactionEndedException exception)
                        {
                            failureThatEndedTheTransaction = new OutboxMessageFailure(message.Id, exception.ToString());
                            throw;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                        {
                            failures.Add(new OutboxMessageFailure(message.Id, exception.Message));
                        }
                    }

                    var deadLetteredIds = await unit.RecordAsync(relayedIds, failures, maxRetries, token);
                    return new RelayBatchOutcome(relayedIds.Count, deadLetteredIds);
                },
                cancellationToken);
        }
        catch (OutboxTransactionEndedException) when (failureThatEndedTheTransaction is { } failure)
        {
            var deadLetteredIds = await store.RunRelayUnitAsync(
                (unit, token) => unit.RecordAsync([], [failure], maxRetries, token),
                cancellationToken);
            return new RelayBatchOutcome(0, deadLetteredIds);
        }
    }

    /// <summary>
    /// The outcome of one relay unit that <see cref="RelayBatchWithOutcomeAsync"/> ran.
    /// </summary>
    /// <param name="Relayed">The number of messages the dispatch delivered.</param>
    /// <param name="DeadLetteredIds">The identifiers of the messages the store dead-lettered.</param>
    public sealed record RelayBatchOutcome(int Relayed, IReadOnlyList<Guid> DeadLetteredIds);
}
