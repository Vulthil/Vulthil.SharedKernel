using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Vulthil.SharedKernel.Outbox;

namespace Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;

/// <summary>
/// SQL Server-specific additions on top of the provider-agnostic <see cref="OutboxMessage"/> mapping, which
/// <c>ApplySqlServerOutbox</c> applies first: the content column is stored as <c>nvarchar(max)</c>, and a filtered
/// index over <c>(OccurredOnUtc, Id)</c> serves the relay's pending-message query (rows neither processed nor
/// dead-lettered). <see cref="PendingIndexFilterConvention"/> writes that filter over the mapped column names.
/// </summary>
internal sealed class OutboxMessageEntityConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.Property(o => o.Content).HasColumnType("nvarchar(max)");
        var index = builder.HasIndex(o => new { o.OccurredOnUtc, o.Id })
            .HasDatabaseName("IX_OutboxMessages_OccurredOnUtc_Id");
        PendingIndexFilterConvention.Apply(index.Metadata);
    }
}
