using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.SharedKernel.Infrastructure.Cosmos;

/// <summary>
/// <see cref="ModelBuilder"/> extensions that apply the Cosmos DB <see cref="OutboxMessage"/> mapping.
/// </summary>
public static class CosmosOutboxModelBuilderExtensions
{
    /// <summary>
    /// Applies the <see cref="OutboxMessage"/> mapping for Cosmos DB: the provider-agnostic mapping
    /// (<see cref="OutboxModelBuilderExtensions.ApplyOutbox"/>) and the document's ETag, which the retention sweep uses to
    /// keep a dead-lettered row that a replay makes pending while the sweep deletes. Consumers can further customize
    /// container and partition settings in their own <see cref="DbContext"/>.
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <returns>The same <see cref="ModelBuilder"/> instance, for chaining.</returns>
    public static ModelBuilder ApplyCosmosOutbox(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyOutbox();
        modelBuilder.Entity<OutboxMessage>().UseETagConcurrency();
        return modelBuilder;
    }
}
