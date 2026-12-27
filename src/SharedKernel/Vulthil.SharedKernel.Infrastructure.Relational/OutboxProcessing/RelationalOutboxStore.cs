using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;

/// <summary>
/// Outbox store for relational database providers. Records processed and failed messages with set-based
/// <c>ExecuteUpdate</c> calls instead of materializing rows, and composes the row-locking fetch statement that
/// provider packages (e.g. Npgsql, MySQL) opt into by overriding
/// <see cref="EntityFrameworkOutboxStore{TContext}.FetchMessagesAsync"/> with a call to
/// <see cref="FetchMessagesWithRowLockAsync"/> and their dialect's lock clause, or to
/// <see cref="FetchMessagesWithSqlAsync"/> when their dialect (e.g. SQL Server) writes the row limit or the lock in
/// another place.
/// </summary>
/// <typeparam name="TContext">The application's <see cref="DbContext"/>, which maps the <see cref="OutboxMessage"/> entity.</typeparam>
public class RelationalOutboxStore<TContext>(TContext dbContext, TimeProvider timeProvider)
    : EntityFrameworkOutboxStore<TContext>(dbContext, timeProvider)
    where TContext : DbContext
{
    private OutboxFetchSql? _fetchSql;

    /// <summary>
    /// Fetches a batch of unprocessed messages with a raw <c>SELECT</c> that ends in <paramref name="rowLockClause"/>
    /// (e.g. <c>FOR UPDATE SKIP LOCKED</c>), so concurrent relay instances claim disjoint rows. The statement is
    /// composed from the model's mapped table and column names, so custom identifiers (a naming convention,
    /// <c>ToTable</c>, or <c>HasColumnName</c>) are supported, and it carries an explicit outer <c>ORDER BY</c> so
    /// dispatch order is deterministic. Provider stores call this from their
    /// <see cref="EntityFrameworkOutboxStore{TContext}.FetchMessagesAsync"/> override.
    /// </summary>
    /// <param name="rowLockClause">
    /// The provider's row-locking clause, appended after the <c>LIMIT</c>; an empty string fetches without locking.
    /// </param>
    /// <param name="batchSize">The maximum number of messages to fetch.</param>
    /// <param name="maxRetries">Messages at or above this retry count are excluded.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The fetched message data, oldest first.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TContext"/> does not map the outbox entity, or one of the relay's columns, to a table.
    /// </exception>
    protected Task<IReadOnlyList<OutboxMessageData>> FetchMessagesWithRowLockAsync(string rowLockClause, int batchSize, int maxRetries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rowLockClause);

        return FetchMessagesWithSqlAsync(
            sql => $"""
                SELECT * FROM {sql.Table}
                WHERE {sql.PendingFilter}
                ORDER BY {sql.OrderBy}
                LIMIT {sql.BatchSize}
                {rowLockClause}
                """,
            batchSize,
            maxRetries,
            cancellationToken);
    }

    /// <summary>
    /// Fetches a batch of unprocessed messages with the raw <c>SELECT</c> that <paramref name="composeSql"/> writes in
    /// the provider's dialect. The parts it gets are composed from the model's mapped table and column names, so custom
    /// identifiers (a naming convention, <c>ToTable</c>, or <c>HasColumnName</c>) are supported, and the statement is
    /// wrapped in an explicit outer <c>ORDER BY</c> so dispatch order is deterministic. Provider stores call this from
    /// their <see cref="EntityFrameworkOutboxStore{TContext}.FetchMessagesAsync"/> override when
    /// <see cref="FetchMessagesWithRowLockAsync"/>, which ends the statement with <c>LIMIT</c> and a lock clause, does
    /// not fit their dialect.
    /// </summary>
    /// <param name="composeSql">
    /// Writes the statement from the parts it gets. The statement must select every column of the table, and use
    /// <see cref="OutboxFetchSql.BatchSize"/> as its row limit.
    /// </param>
    /// <param name="batchSize">The maximum number of messages to fetch.</param>
    /// <param name="maxRetries">Messages at or above this retry count are excluded.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>The fetched message data, oldest first.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TContext"/> does not map the outbox entity, or one of the relay's columns, to a table.
    /// </exception>
    protected async Task<IReadOnlyList<OutboxMessageData>> FetchMessagesWithSqlAsync(Func<OutboxFetchSql, string> composeSql, int batchSize, int maxRetries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(composeSql);
        _fetchSql ??= OutboxSqlIdentifiers.Resolve(DbContext).ToFetchSql();

        return await OutboxMessages
            .FromSql(FormattableStringFactory.Create(composeSql(_fetchSql), maxRetries, batchSize))
            .OrderBy(x => x.OccurredOnUtc)
            .ThenBy(x => x.Id)
            .Select(x => new OutboxMessageData(x.Id, x.Type, x.Content, x.TraceParent, x.TraceState, x.Destination, x.Metadata))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Also checks the ADO.NET transaction: a client that learns from the server that a transaction is over (SQL Server
    /// does) detaches it from its connection. That works on a connection without savepoints too.
    /// </remarks>
    protected override bool HasTransactionEnded(IDbContextTransaction transaction) =>
        base.HasTransactionEnded(transaction) || IsDetached(transaction.GetDbTransaction());

    private static bool IsDetached(DbTransaction transaction)
    {
        try
        {
            return transaction.Connection is null;
        }
        catch (ObjectDisposedException)
        {
            // Npgsql disposes the transaction of a lost connection, and then this property throws.
            return true;
        }
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<Guid>> UpdateMessagesAsync(IReadOnlyList<Guid> successIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, DateTimeOffset processedOnUtc, CancellationToken cancellationToken)
    {
        if (successIds.Count > 0)
        {
            await OutboxMessages
                .Where(x => successIds.Contains(x.Id))
                .ExecuteUpdateAsync(
                    setter => setter.SetProperty(o => o.ProcessedOnUtc, processedOnUtc),
                    cancellationToken).ConfigureAwait(false);
        }

        foreach (var failure in failures)
        {
            await OutboxMessages
                .Where(x => x.Id == failure.Id && x.ProcessedOnUtc == null && x.FailedOnUtc == null)
                .ExecuteUpdateAsync(
                    setter => setter
                        .SetProperty(o => o.RetryCount, o => o.RetryCount + 1)
                        .SetProperty(o => o.Error, failure.Error),
                    cancellationToken).ConfigureAwait(false);
        }

        if (failures.Count == 0)
        {
            return [];
        }

        var failedIds = failures.Select(f => f.Id).ToList();
        var reachedMaxRetries = OutboxMessages.Where(x =>
            failedIds.Contains(x.Id) && x.ProcessedOnUtc == null && x.FailedOnUtc == null && x.RetryCount >= maxRetries);
        var deadLettered = await reachedMaxRetries
            .Select(x => new { x.Id, x.RetryCount, x.Error })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (deadLettered.Count == 0)
        {
            return [];
        }

        await reachedMaxRetries
            .ExecuteUpdateAsync(
                setter => setter.SetProperty(o => o.FailedOnUtc, processedOnUtc),
                cancellationToken).ConfigureAwait(false);

        foreach (var item in deadLettered)
        {
            Logger.LogError("Outbox message {OutboxMessageId} dead-lettered after {RetryCount} failed attempts: {OutboxError}", item.Id, item.RetryCount, item.Error);
        }

        return deadLettered.ConvertAll(item => item.Id);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Selects the keys of the oldest dead-lettered rows first and updates by key, so a single call never changes more than
    /// <paramref name="batchSize"/> rows.
    /// </remarks>
    public override async Task<int> ResetDeadLetteredAsync(DateTimeOffset deadLetteredUntilUtc, int batchSize, CancellationToken cancellationToken)
    {
        var ids = await OutboxMessages
            .Where(o => o.FailedOnUtc != null && o.FailedOnUtc <= deadLetteredUntilUtc)
            .OrderBy(o => o.OccurredOnUtc)
            .Take(batchSize)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return ids.Count == 0 ? 0 : await ResetDeadLetteredAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override Task<int> ResetDeadLetteredAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken) =>
        OutboxMessages
            .Where(o => messageIds.Contains(o.Id) && o.FailedOnUtc != null)
            .ExecuteUpdateAsync(
                setter => setter
                    .SetProperty(o => o.FailedOnUtc, (DateTimeOffset?)null)
                    .SetProperty(o => o.RetryCount, 0),
                cancellationToken);

    private sealed record OutboxSqlIdentifiers(string Table, string Id, string OccurredOnUtc, string ProcessedOnUtc, string FailedOnUtc, string RetryCount)
    {
        // {0} and {1} are the composite-format positions of the maxRetries and batchSize arguments of FromSql.
        public OutboxFetchSql ToFetchSql() => new(
            Table,
            $"{ProcessedOnUtc} IS NULL AND {FailedOnUtc} IS NULL AND {RetryCount} < {{0}}",
            $"{OccurredOnUtc}, {Id}",
            "{1}");

        public static OutboxSqlIdentifiers Resolve(TContext dbContext)
        {
            var entityType = dbContext.Model.FindEntityType(typeof(OutboxMessage))
                ?? throw new InvalidOperationException(
                    $"'{typeof(TContext).Name}' does not map the OutboxMessage entity; apply the outbox mapping (ApplyOutbox, or your provider's Apply*Outbox extension) in OnModelCreating.");
            var tableName = entityType.GetTableName()
                ?? throw new InvalidOperationException(
                    $"The OutboxMessage entity in '{typeof(TContext).Name}' is not mapped to a table, so the relay fetch SQL cannot be composed.");
            var storeObject = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
            var sqlGenerationHelper = dbContext.GetService<ISqlGenerationHelper>();

            return new OutboxSqlIdentifiers(
                sqlGenerationHelper.DelimitIdentifier(tableName, entityType.GetSchema()),
                Column(nameof(OutboxMessage.Id)),
                Column(nameof(OutboxMessage.OccurredOnUtc)),
                Column(nameof(OutboxMessage.ProcessedOnUtc)),
                Column(nameof(OutboxMessage.FailedOnUtc)),
                Column(nameof(OutboxMessage.RetryCount)));

            string Column(string propertyName)
            {
                var columnName = entityType.FindProperty(propertyName)?.GetColumnName(storeObject)
                    ?? throw new InvalidOperationException(
                        $"The OutboxMessage property '{propertyName}' is not mapped to a column of '{tableName}', so the relay fetch SQL cannot be composed.");
                return sqlGenerationHelper.DelimitIdentifier(columnName);
            }
        }
    }
}
