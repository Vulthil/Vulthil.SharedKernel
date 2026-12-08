using Microsoft.EntityFrameworkCore;
using Shipments.Domain;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Relational;
using Vulthil.SharedKernel.Infrastructure.MySql;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Shipments.Infrastructure;

/// <summary>
/// The MySQL context of the Shipments service. It derives from <see cref="DbContext"/> directly: <c>AddDbContext</c>
/// gives the host its unit of work, <see cref="ISaveOutboxMessages"/> makes it the outbox store, and
/// <see cref="ISaveInboxMessages"/> lets the relational inbox write its markers in the consumer's transaction.
/// </summary>
public sealed class ShipmentsDbContext(DbContextOptions<ShipmentsDbContext> options) : DbContext(options), ISaveOutboxMessages, ISaveInboxMessages
{
    public DbSet<Shipment> Shipments => Set<Shipment>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ShipmentsDbContext).Assembly);
        modelBuilder.ApplyMySqlOutbox();
        modelBuilder.ApplyRelationalInbox();
    }
}
