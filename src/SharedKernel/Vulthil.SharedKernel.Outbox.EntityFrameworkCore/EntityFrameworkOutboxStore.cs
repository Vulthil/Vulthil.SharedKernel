using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Vulthil.SharedKernel.Application.Data;

namespace Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

/// <summary>
/// Entity Framework Core implementation of <see cref="IOutboxStore"/>. It owns the relay's transactional boundary —
/// runs each relay unit inside the context's execution strategy, opens the transaction, claims, runs each in-scope
/// dispatch as a step behind a savepoint, records through the unit, and commits — and exposes the capture surface used
/// by bus-publish filters. Provider packages derive from
/// this type to add row-level locking (<see cref="FetchMessagesAsync"/>), set-based updates
/// (<see cref="UpdateMessagesAsync"/>), or a no-op transaction (<see cref="BeginTransactionAsync"/>).
/// </summary>
/// <typeparam name="TContext">The application's <see cref="DbContext"/>, which maps the <see cref="OutboxMessage"/> entity.</typeparam>
public class EntityFrameworkOutboxStore<TContext> : IOutboxStore, IOutboxRetentionStore, IOutboxDeadLetterStore
    where TContext : DbContext
{
    private const string RelayStepSavepoint = "vulthil_outbox_relay_step";

    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityFrameworkOutboxStore{TContext}"/> class.
    /// </summary>
    /// <param name="dbContext">The application's persistence context.</param>
    /// <param name="timeProvider">The time provider used to stamp processed messages.</param>
    public EntityFrameworkOutboxStore(TContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);

        DbContext = dbContext;
        _timeProvider = timeProvider;
        Logger = dbContext.GetService<ILoggerFactory>().CreateLogger(GetType());
    }

    /// <summary>Gets the application's persistence context.</summary>
    protected TContext DbContext { get; }

    /// <summary>Gets a logger resolved from the persistence context's logging integration.</summary>
    protected ILogger Logger { get; }

    /// <summary>Gets the tracked outbox message set.</summary>
    protected DbSet<OutboxMessage> OutboxMessages => DbContext.Set<OutboxMessage>();

    /// <inheritdoc />
    public bool IsInTransaction => DbContext.Database.CurrentTransaction is not null;

    /// <inheritdoc />
    public void AddOutboxMessage(OutboxMessage message) => OutboxMessages.Add(message);

    /// <inheritdoc />
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => DbContext.SaveChangesAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Every run of the unit starts from an empty change tracker, so a run the execution strategy retries never sees
    /// entities an abandoned run left behind.
    /// </remarks>
    public Task<TResult> RunRelayUnitAsync<TResult>(Func<IOutboxRelayUnit, CancellationToken, Task<TResult>> unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);

        var strategy = DbContext.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(
            async token =>
            {
                DbContext.ChangeTracker.Clear();
                return await RunRelayUnitInTransactionAsync(unit, token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private async Task<TResult> RunRelayUnitInTransactionAsync<TResult>(Func<IOutboxRelayUnit, CancellationToken, Task<TResult>> unit, CancellationToken cancellationToken)
    {
        var transaction = await BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var contextTransaction = transaction is null ? null : DbContext.Database.CurrentTransaction;
            var result = await unit(new RelayUnit(this, contextTransaction), cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs one in-scope dispatch as a step of the open relay unit: a savepoint before it, a save of the changes it left
    /// pending after it, and an undo when either throws. A step after which the transaction is over throws
    /// <see cref="OutboxTransactionEndedException"/>, whether the step failed or not.
    /// </summary>
    private async Task RunRelayStepAsync(Func<CancellationToken, Task> step, IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        await UseSavepointAsync(transaction, static (savepoint, token) => savepoint.CreateSavepointAsync(RelayStepSavepoint, token), stepException: null, cancellationToken).ConfigureAwait(false);

        try
        {
            await step(cancellationToken).ConfigureAwait(false);
            await DbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            await UndoRelayStepAsync(transaction, exception, cancellationToken).ConfigureAwait(false);
            throw;
        }

        await UseSavepointAsync(transaction, static (savepoint, token) => savepoint.ReleaseSavepointAsync(RelayStepSavepoint, token), stepException: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task UndoRelayStepAsync(IDbContextTransaction? transaction, Exception stepException, CancellationToken cancellationToken)
    {
        // A failed statement leaves a PostgreSQL transaction aborted until it rolls back to a savepoint, and a failed
        // save leaves its entities tracked, so a later save would retry them; both would fail every step after this one.
        await UseSavepointAsync(
            transaction,
            static async (savepoint, token) =>
            {
                await savepoint.RollbackToSavepointAsync(RelayStepSavepoint, token).ConfigureAwait(false);
                await savepoint.ReleaseSavepointAsync(RelayStepSavepoint, token).ConfigureAwait(false);
            },
            stepException,
            cancellationToken).ConfigureAwait(false);

        DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Runs one savepoint operation on the unit's transaction, if the provider has savepoints, and throws
    /// <see cref="OutboxTransactionEndedException"/> when the transaction is over.
    /// </summary>
    private async Task UseSavepointAsync(IDbContextTransaction? transaction, Func<IDbContextTransaction, CancellationToken, Task> operation, Exception? stepException, CancellationToken cancellationToken)
    {
        if (transaction is null)
        {
            return;
        }

        if (HasTransactionEnded(transaction))
        {
            throw new OutboxTransactionEndedException(stepException);
        }

        if (!transaction.SupportsSavepoints)
        {
            return;
        }

        try
        {
            await operation(transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // MySQL rolls back the whole transaction on a deadlock, and the client does not notice: every later
            // statement commits on its own. The missing savepoint is the only sign, so any failure of a savepoint
            // operation abandons the unit. The recorded error must name the handler's error, not only this one.
            throw new OutboxTransactionEndedException(stepException is null ? exception : new AggregateException(stepException, exception));
        }
    }

    /// <summary>
    /// Returns whether <paramref name="transaction"/>, which the relay unit runs in, is known to be over before the unit
    /// committed it. The default compares it with the context's current transaction, because EF Core drops a transaction
    /// that was completed or whose connection it had to open again. A database can also end a transaction without a sign
    /// on the client; the store finds that through the savepoint of each step, so an override only adds what a savepoint
    /// cannot show.
    /// </summary>
    /// <param name="transaction">The transaction that the relay unit opened.</param>
    /// <returns><see langword="true"/> when the transaction is over; otherwise, <see langword="false"/>.</returns>
    protected virtual bool HasTransactionEnded(IDbContextTransaction transaction) =>
        !ReferenceEquals(DbContext.Database.CurrentTransaction, transaction);

    /// <summary>
    /// Begins the transaction for a relay unit. The default enlists the context's <see cref="IUnitOfWork"/> when the
    /// context implements it, and otherwise opens a transaction on the context's database; providers without ambient
    /// transactions (e.g. Cosmos) override this.
    /// </summary>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The transaction to commit on success, or <see langword="null"/> when none is used.</returns>
    protected virtual async Task<IUnitOfWorkTransaction?> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        if (DbContext is IUnitOfWork unitOfWork)
        {
            return await unitOfWork.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ContextTransaction(await DbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Fetches a batch of unprocessed messages for a relay unit's claim. Providers override this to add row-level
    /// locking (e.g. <c>FOR UPDATE SKIP LOCKED</c>).
    /// </summary>
    /// <param name="batchSize">The maximum number of messages to fetch.</param>
    /// <param name="maxRetries">Messages at or above this retry count are excluded.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The fetched message data.</returns>
    protected virtual async Task<IReadOnlyList<OutboxMessageData>> FetchMessagesAsync(int batchSize, int maxRetries, CancellationToken cancellationToken) =>
        await OutboxMessages
            .Where(o => o.ProcessedOnUtc == null && o.FailedOnUtc == null && o.RetryCount < maxRetries)
            .OrderBy(o => o.OccurredOnUtc)
            .ThenBy(o => o.Id)
            .Take(batchSize)
            .Select(x => new OutboxMessageData(x.Id, x.Type, x.Content, x.TraceParent, x.TraceState, x.Destination, x.Metadata))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Records processed and failed messages, dead-lettering any that reach <paramref name="maxRetries"/>. The default
    /// fetches every affected row in a single query, applies the outcome in memory, and saves once; relational
    /// providers override this with set-based <c>ExecuteUpdate</c> calls.
    /// </summary>
    /// <param name="successIds">Identifiers of successfully delivered messages.</param>
    /// <param name="failures">Failures to record with a retry increment.</param>
    /// <param name="maxRetries">Failed messages reaching this retry count are dead-lettered (their <c>FailedOnUtc</c> is set).</param>
    /// <param name="processedOnUtc">The timestamp to record for processed or dead-lettered messages.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The identifiers of the messages this call dead-lettered.</returns>
    protected virtual async Task<IReadOnlyList<Guid>> UpdateMessagesAsync(IReadOnlyList<Guid> successIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, DateTimeOffset processedOnUtc, CancellationToken cancellationToken)
    {
        if (successIds.Count == 0 && failures.Count == 0)
        {
            return [];
        }

        var errorsById = failures.ToDictionary(failure => failure.Id, failure => failure.Error);
        var ids = successIds.Concat(errorsById.Keys).ToList();
        var messages = await OutboxMessages.Where(x => ids.Contains(x.Id)).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var deadLetteredIds = new List<Guid>();

        foreach (var message in messages)
        {
            if (errorsById.TryGetValue(message.Id, out var error))
            {
                if (IsPending(message) && RecordFailure(message, error, maxRetries, processedOnUtc))
                {
                    deadLetteredIds.Add(message.Id);
                }
            }
            else
            {
                message.ProcessedOnUtc = processedOnUtc;
            }
        }

        await SaveUpdatedMessagesAsync(cancellationToken).ConfigureAwait(false);
        return deadLetteredIds;
    }

    private static bool IsPending(OutboxMessage message) => message is { ProcessedOnUtc: null, FailedOnUtc: null };

    /// <summary>
    /// Saves the tracked rows that <see cref="UpdateMessagesAsync"/> or a reset of dead-lettered rows changed.
    /// </summary>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>A task that represents the asynchronous save.</returns>
    protected virtual Task SaveUpdatedMessagesAsync(CancellationToken cancellationToken) =>
        DbContext.SaveChangesAsync(cancellationToken);

    /// <summary>
    /// Records a failed delivery of <paramref name="message"/> and dead-letters it when its retry count reaches
    /// <paramref name="maxRetries"/>.
    /// </summary>
    /// <returns><see langword="true"/> when the failure dead-lettered the message.</returns>
    private bool RecordFailure(OutboxMessage message, string error, int maxRetries, DateTimeOffset processedOnUtc)
    {
        message.RetryCount++;
        message.Error = error;

        if (message.RetryCount >= maxRetries)
        {
            message.FailedOnUtc = processedOnUtc;
            Logger.LogError("Outbox message {OutboxMessageId} dead-lettered after {RetryCount} failed attempts: {OutboxError}", message.Id, message.RetryCount, message.Error);
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Selects the keys of the oldest eligible rows first and deletes by key, so a single call never removes more
    /// than <paramref name="batchSize"/> rows — a large backlog is drained in bounded, short-lived deletes instead
    /// of one long-locking statement. The delete checks again that a row is not pending, because a dead-lettered row can
    /// become pending between the two statements (see <see cref="IOutboxDeadLetterStore"/>). A store for a provider
    /// without <c>ExecuteDelete</c> (e.g. Cosmos DB) overrides this and needs its own check.
    /// </remarks>
    public virtual async Task<int> DeleteProcessedAsync(DateTimeOffset processedOlderThanUtc, DateTimeOffset deadLetteredOlderThanUtc, int batchSize, CancellationToken cancellationToken)
    {
        var ids = await OutboxMessages
            .Where(o => o.ProcessedOnUtc != null && o.ProcessedOnUtc < processedOlderThanUtc
                || o.FailedOnUtc != null && o.FailedOnUtc < deadLetteredOlderThanUtc)
            .OrderBy(o => o.OccurredOnUtc)
            .Take(batchSize)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (ids.Count == 0)
        {
            return 0;
        }

        return await OutboxMessages
            .Where(o => ids.Contains(o.Id) && (o.ProcessedOnUtc != null || o.FailedOnUtc != null))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual Task<int> ResetDeadLetteredAsync(DateTimeOffset deadLetteredUntilUtc, int batchSize, CancellationToken cancellationToken) =>
        ResetAndSaveAsync(
            OutboxMessages
                .Where(o => o.FailedOnUtc != null && o.FailedOnUtc <= deadLetteredUntilUtc)
                .OrderBy(o => o.OccurredOnUtc)
                .Take(batchSize),
            cancellationToken);

    /// <inheritdoc />
    public virtual Task<int> ResetDeadLetteredAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken) =>
        ResetAndSaveAsync(OutboxMessages.Where(o => messageIds.Contains(o.Id) && o.FailedOnUtc != null), cancellationToken);

    private async Task<int> ResetAndSaveAsync(IQueryable<OutboxMessage> deadLettered, CancellationToken cancellationToken)
    {
        var rows = await deadLettered.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            row.FailedOnUtc = null;
            row.RetryCount = 0;
        }

        await SaveUpdatedMessagesAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    /// <summary>
    /// The claim, step and record operations of one relay unit, run on the store's open transaction, if any.
    /// </summary>
    private sealed class RelayUnit(EntityFrameworkOutboxStore<TContext> store, IDbContextTransaction? transaction) : IOutboxRelayUnit
    {
        public Task<IReadOnlyList<OutboxMessageData>> ClaimAsync(int batchSize, int maxRetries, CancellationToken cancellationToken) =>
            store.FetchMessagesAsync(batchSize, maxRetries, cancellationToken);

        public Task RunStepAsync(Func<CancellationToken, Task> step, CancellationToken cancellationToken) =>
            store.RunRelayStepAsync(step, transaction, cancellationToken);

        public Task<IReadOnlyList<Guid>> RecordAsync(IReadOnlyList<Guid> relayedIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, CancellationToken cancellationToken) =>
            store.UpdateMessagesAsync(relayedIds, failures, maxRetries, store._timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <summary>
    /// A relay unit's transaction on the context's database, for a context that does not implement
    /// <see cref="IUnitOfWork"/>.
    /// </summary>
    private sealed class ContextTransaction(IDbContextTransaction transaction) : IUnitOfWorkTransaction
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => transaction.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken = default) => transaction.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
