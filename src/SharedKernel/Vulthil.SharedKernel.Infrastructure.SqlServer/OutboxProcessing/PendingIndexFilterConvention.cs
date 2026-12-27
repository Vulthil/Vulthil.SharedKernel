using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Vulthil.SharedKernel.Outbox;

namespace Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;

/// <summary>
/// Writes the filter of the SQL Server pending-message index (rows neither processed nor dead-lettered) over the
/// mapped <c>ProcessedOnUtc</c> and <c>FailedOnUtc</c> column names. <see cref="OutboxMessageEntityConfiguration"/>
/// writes it from the names mapped when <c>ApplySqlServerOutbox</c> runs, which already include a naming convention's
/// renames; at model finalizing this convention writes it again from the final names, so <c>HasColumnName</c>
/// renames made after that call are honored too. Only a filter that the mapping wrote is rewritten: a filter the
/// application sets on the index, or an index over the same columns that the application adds without a filter, is
/// left as it is.
/// </summary>
/// <remarks>
/// The filter is written with data-annotation precedence. The SQL Server provider has an index convention of its own
/// that removes a convention-level filter from every non-unique index when a column of that index is renamed; the
/// higher precedence keeps the filter, and still yields to a filter the application sets.
/// </remarks>
internal sealed class PendingIndexFilterConvention : IModelFinalizingConvention
{
    /// <summary>
    /// Writes the filter of <paramref name="index"/> from the column names its entity type maps now. A filter the
    /// application sets on the index wins, and the finalizing pass may still replace this one.
    /// </summary>
    /// <param name="index">The pending-message index of the <see cref="OutboxMessage"/> entity type.</param>
    public static void Apply(IMutableIndex index)
    {
        var conventionIndex = (IConventionIndex)index;
        if (Filter(conventionIndex.DeclaringEntityType) is { } filter)
        {
            conventionIndex.Builder.HasFilter(filter, fromDataAnnotation: true);
        }
    }

    /// <inheritdoc />
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        if (modelBuilder.Metadata.FindEntityType(typeof(OutboxMessage)) is not { } entityType
            || FindPendingIndex(entityType) is not { } index
            || Filter(entityType) is not { } filter)
        {
            return;
        }

        index.Builder.HasFilter(filter, fromDataAnnotation: true);
    }

    // This assembly is compiled against EF Core 10 and runs on EF Core 11 too. EF Core 11 changed the signatures of
    // FindIndex and IConventionIndex.Properties, so a call to either throws a MissingMethodException there.
    private static IConventionIndex? FindPendingIndex(IConventionEntityType entityType) =>
        entityType.FindProperty(nameof(OutboxMessage.OccurredOnUtc)) is { } occurredOnUtc
        && entityType.FindProperty(nameof(OutboxMessage.Id)) is { } id
            ? occurredOnUtc.GetContainingIndexes()
                .Intersect(id.GetContainingIndexes())
                .FirstOrDefault(index => index.Name is null && index.GetFilterConfigurationSource() == ConfigurationSource.DataAnnotation)
            : null;

    private static string? Filter(IReadOnlyEntityType entityType)
    {
        if (StoreObjectIdentifier.Create(entityType, StoreObjectType.Table) is not { } table
            || entityType.FindProperty(nameof(OutboxMessage.ProcessedOnUtc))?.GetColumnName(table) is not { } processedOnUtc
            || entityType.FindProperty(nameof(OutboxMessage.FailedOnUtc))?.GetColumnName(table) is not { } failedOnUtc)
        {
            return null;
        }

        return $"{Quote(processedOnUtc)} IS NULL AND {Quote(failedOnUtc)} IS NULL";
    }

    private static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
}
