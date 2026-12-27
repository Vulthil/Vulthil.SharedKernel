using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;

namespace Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;

/// <summary>
/// SQL Server-optimized outbox store that fetches messages with <c>SELECT TOP (n) ... WITH (UPDLOCK, READPAST, ROWLOCK,
/// READCOMMITTEDLOCK)</c> so multiple processors can drain distinct rows concurrently. The statement is composed through
/// <see cref="RelationalOutboxStore{TContext}.FetchMessagesWithSqlAsync"/> from the model's mapped table and
/// column names, so custom identifiers (a naming convention, <c>ToTable</c>, or <c>HasColumnName</c>) are supported.
/// </summary>
/// <remarks>
/// The claim locks only the rows it returns when the filtered index of
/// <see cref="SqlServerOutboxModelBuilderExtensions.ApplySqlServerOutbox"/> exists. Rows with the same
/// <see cref="OutboxMessage.OccurredOnUtc"/> are dispatched in the order in which SQL Server sorts their
/// <see cref="OutboxMessage.Id"/>. That order is stable, but it is not the order in which the rows were created,
/// because SQL Server compares the last bytes of a <c>uniqueidentifier</c> first.
/// </remarks>
/// <typeparam name="TContext">The application's <see cref="DbContext"/>, which maps the <see cref="OutboxMessage"/> entity.</typeparam>
public class SqlServerOutboxStore<TContext>(TContext dbContext, TimeProvider timeProvider)
    : RelationalOutboxStore<TContext>(dbContext, timeProvider)
    where TContext : DbContext
{
    // UPDLOCK keeps the row locks until the transaction ends, READPAST skips rows that another relay holds, and ROWLOCK
    // keeps a claim from locking whole pages. READCOMMITTEDLOCK is the hint that SQL Server documents for READPAST in a
    // database with READ_COMMITTED_SNAPSHOT on, which is the Azure SQL default.
    private const string RowLockHints = "UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK";

    private IReadOnlyList<OutboxMessageData> _claimed = [];

    /// <summary>
    /// Gets a value indicating whether SQL Server ended the relay unit's transaction before its commit. The client
    /// detaches a transaction from its connection when the server reports that the transaction is over.
    /// </summary>
    private bool TransactionHasEnded =>
        DbContext.Database.CurrentTransaction is { } transaction && transaction.GetDbTransaction().Connection is null;

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<OutboxMessageData>> FetchMessagesAsync(int batchSize, int maxRetries, CancellationToken cancellationToken)
    {
        _claimed = await FetchMessagesWithSqlAsync(
            static sql => $"""
                SELECT TOP ({sql.BatchSize}) * FROM {sql.Table} WITH ({RowLockHints})
                WHERE {sql.PendingFilter}
                ORDER BY {sql.OrderBy}
                """,
            batchSize,
            maxRetries,
            cancellationToken).ConfigureAwait(false);

        return _claimed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Records one message per statement. SQL Server can run an update of several keys as a scan, which waits for the
    /// rows that other relays claimed, so two relays deadlock; an update of one key always seeks that key.
    /// <para>
    /// Some errors in a handler's statement (for example a failed conversion, a deadlock, or any error under
    /// <c>SET XACT_ABORT ON</c>) make SQL Server roll back the whole relay transaction, and no savepoint survives. The
    /// writes of the messages dispatched before it are then gone, so nothing is marked processed: only the failed
    /// message gets its retry count and error, and the others are relayed again.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">SQL Server ended the relay transaction before its commit.</exception>
    protected override async Task<IReadOnlyList<Guid>> UpdateMessagesAsync(IReadOnlyList<Guid> successIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, DateTimeOffset processedOnUtc, CancellationToken cancellationToken)
    {
        if (TransactionHasEnded)
        {
            await base.UpdateMessagesAsync([], FindFailureBehindEndedTransaction(failures), maxRetries, processedOnUtc, cancellationToken).ConfigureAwait(false);

            throw new InvalidOperationException(
                "SQL Server ended the outbox relay transaction before its commit, because of an error in the dispatch of one message. That message has the error recorded, and no message of the batch is marked processed.");
        }

        foreach (var id in successIds)
        {
            await base.UpdateMessagesAsync([id], [], maxRetries, processedOnUtc, cancellationToken).ConfigureAwait(false);
        }

        var deadLetteredIds = new List<Guid>();
        foreach (var failure in failures)
        {
            deadLetteredIds.AddRange(await base.UpdateMessagesAsync([], [failure], maxRetries, processedOnUtc, cancellationToken).ConfigureAwait(false));
        }

        return deadLetteredIds;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Resets one row per statement. SQL Server can run an update of several keys as a scan, which waits for the rows that
    /// a running relay claimed until that relay commits; an update of one key always seeks that key.
    /// </remarks>
    public override async Task<int> ResetDeadLetteredAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);

        var reset = 0;
        foreach (var id in messageIds)
        {
            reset += await base.ResetDeadLetteredAsync([id], cancellationToken).ConfigureAwait(false);
        }

        return reset;
    }

    /// <summary>
    /// Finds the message to blame for the end of the transaction: the first one of the last unbroken run of failures,
    /// in dispatch order. Every message after the one that ended the transaction fails too, because its savepoint
    /// cannot be created, so a later message of the run may have done nothing wrong. When messages failed for reasons
    /// of their own directly before it, the first of them is blamed instead; the real one is found after they succeed
    /// or are dead-lettered.
    /// </summary>
    /// <returns>The failure of that message, or an empty list when no message failed.</returns>
    private List<OutboxMessageFailure> FindFailureBehindEndedTransaction(IReadOnlyList<OutboxMessageFailure> failures)
    {
        var failuresById = failures.ToDictionary(failure => failure.Id);

        // Successes after the end are skipped first: with multiple active result sets on there are no savepoints, so a
        // later message can succeed.
        return _claimed
            .Reverse()
            .SkipWhile(message => !failuresById.ContainsKey(message.Id))
            .TakeWhile(message => failuresById.ContainsKey(message.Id))
            .TakeLast(1)
            .Select(message => failuresById[message.Id])
            .ToList();
    }
}
