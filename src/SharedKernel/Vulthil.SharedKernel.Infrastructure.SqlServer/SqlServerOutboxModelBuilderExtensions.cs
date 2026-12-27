using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure.SqlServer;

/// <summary>
/// <see cref="ModelBuilder"/> extensions that apply the SQL Server-optimized <see cref="OutboxMessage"/> mapping.
/// </summary>
public static class SqlServerOutboxModelBuilderExtensions
{
    /// <summary>
    /// Applies the provider-agnostic <see cref="OutboxMessage"/> mapping (<see cref="OutboxModelBuilderExtensions.ApplyOutbox"/>)
    /// and the SQL Server-optimized additions on top of it: the content column is stored as <c>nvarchar(max)</c> and a
    /// filtered index over <c>(OccurredOnUtc, Id)</c> serves the relay's pending-message query (rows that are neither
    /// processed nor dead-lettered).
    /// </summary>
    /// <remarks>
    /// The relay needs the index to share work, not only for speed: with it, a relay locks only the rows it claims.
    /// Without it, SQL Server sorts, and so locks, every pending row, and a second relay instance claims nothing until
    /// the first one commits.
    /// <para>
    /// The index filter names the mapped <c>ProcessedOnUtc</c> and <c>FailedOnUtc</c> columns, so renamed outbox
    /// columns are supported. A naming convention (for example <c>UseSnakeCaseNamingConvention</c>) has renamed them
    /// before this call runs. For a context registered through
    /// <see cref="DependencyInjectionExtensions.UseSqlServer{TDbContext}"/>, a model convention writes the filter again
    /// from the final mapping, so <c>HasColumnName</c> renames can come before or after this call. For a context
    /// registered another way, the filter uses the names mapped when this call runs, so apply <c>HasColumnName</c>
    /// renames first. A filter that the application sets on the index itself is kept.
    /// </para>
    /// </remarks>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <returns>The same <see cref="ModelBuilder"/> instance, for chaining.</returns>
    public static ModelBuilder ApplySqlServerOutbox(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        return modelBuilder.ApplyOutbox().ApplyConfiguration(new OutboxMessageEntityConfiguration());
    }
}
