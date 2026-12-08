using Catalog.Domain;
using Catalog.Search;
using Microsoft.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Cosmos;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Infrastructure.Cosmos;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Catalog.Infrastructure;

/// <summary>
/// The Cosmos DB context of the Catalog service. It holds the products, the search module's entries, the outbox and
/// the inbox markers, each in a container of its own. It derives from <see cref="DbContext"/> directly:
/// <c>AddDbContext</c> gives the host its unit of work, and <see cref="ISaveOutboxMessages"/> makes it the outbox store.
/// </summary>
public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options)
    : DbContext(options), ISaveOutboxMessages, ISaveInboxMessages, ISearchIndexStore
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<ProductSearchEntry> SearchEntries => Set<ProductSearchEntry>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(CatalogDbContext).Assembly);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SearchModule).Assembly);
        modelBuilder.ApplyCosmosOutbox();
        modelBuilder.ApplyCosmosInbox();
    }
}
