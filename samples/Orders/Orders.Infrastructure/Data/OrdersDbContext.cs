using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage;
using Varig.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Relational;
using Vulthil.SharedKernel.Infrastructure.Npgsql;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Orders.Application;
using Orders.Domain.Orders;
using Orders.Domain.Fulfillments;

namespace Orders.Infrastructure.Data;

/// <summary>
/// The context the service runs on. It derives from <see cref="DbContext"/> directly: <c>AddDbContext</c> gives the
/// host its unit of work, <see cref="ISaveOutboxMessages"/> makes it the outbox store, and
/// <see cref="ISaveInboxMessages"/> lets the relational inbox write its markers in the consumer's transaction.
/// <c>ApplyVarig</c> maps the tables in which Varig keeps the runs of the checkout saga.
/// </summary>
public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options), IOrdersDbContext, ISaveOutboxMessages, ISaveInboxMessages
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Fulfillment> Fulfillments => Set<Fulfillment>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(OrdersDbContext).Assembly);
        modelBuilder.ApplyNpgsqlOutbox();
        modelBuilder.ApplyRelationalInbox();
        modelBuilder.ApplyVarig();
    }
}

public class OrdersDbContextFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<OrdersDbContext>();

#pragma warning disable S2068 // Credentials should not be hard-coded
        optionsBuilder.UseNpgsql("Host=localhost;Port=5432;Database=__dummy__;Username=__dummy__;Password=__dummy__;Pooling=false",
 o => o.ExecutionStrategy(d => new NonRetryingExecutionStrategy(d)));
#pragma warning restore S2068 // Credentials should not be hard-coded

        return new OrdersDbContext(optionsBuilder.Options);
    }
}
