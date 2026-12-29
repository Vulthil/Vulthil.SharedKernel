using Vulthil.SharedKernel.Outbox;

namespace Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;

/// <summary>
/// The parts of a relay fetch statement that are the same in every SQL dialect, composed from the model's mapped table
/// and column names. A provider store puts them into its dialect's <c>SELECT</c>, see
/// <see cref="RelationalOutboxStore{TContext}.FetchMessagesWithSqlAsync"/>.
/// </summary>
public sealed class OutboxFetchSql
{
    internal OutboxFetchSql(string table, string pendingFilter, string orderBy, string batchSize)
    {
        Table = table;
        PendingFilter = pendingFilter;
        OrderBy = orderBy;
        BatchSize = batchSize;
    }

    /// <summary>
    /// Gets the quoted name of the outbox table, with its schema when it has one.
    /// </summary>
    public string Table { get; }

    /// <summary>
    /// Gets the condition for the <c>WHERE</c> clause: the rows that are neither processed nor dead-lettered and whose
    /// retry count is below the limit of the fetch.
    /// </summary>
    public string PendingFilter { get; }

    /// <summary>
    /// Gets the columns for the <c>ORDER BY</c> clause: <see cref="OutboxMessage.OccurredOnUtc"/>, then
    /// <see cref="OutboxMessage.Id"/>.
    /// </summary>
    public string OrderBy { get; }

    /// <summary>
    /// Gets the placeholder of the parameter that holds the maximum number of rows to fetch, for example for
    /// <c>LIMIT</c> or <c>TOP</c>.
    /// </summary>
    public string BatchSize { get; }
}
