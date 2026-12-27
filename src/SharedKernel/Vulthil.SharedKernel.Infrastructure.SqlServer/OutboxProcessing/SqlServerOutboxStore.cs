using Microsoft.EntityFrameworkCore;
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

    /// <inheritdoc />
    protected override Task<IReadOnlyList<OutboxMessageData>> FetchMessagesAsync(int batchSize, int maxRetries, CancellationToken cancellationToken) =>
        FetchMessagesWithSqlAsync(
            static sql => $"""
                SELECT TOP ({sql.BatchSize}) * FROM {sql.Table} WITH ({RowLockHints})
                WHERE {sql.PendingFilter}
                ORDER BY {sql.OrderBy}
                """,
            batchSize,
            maxRetries,
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Records one message per statement. SQL Server can run an update of several keys as a scan, which waits for the
    /// rows that other relays claimed, so two relays deadlock; an update of one key always seeks that key.
    /// </remarks>
    protected override async Task<IReadOnlyList<Guid>> UpdateMessagesAsync(IReadOnlyList<Guid> successIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, DateTimeOffset processedOnUtc, CancellationToken cancellationToken)
    {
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
}
