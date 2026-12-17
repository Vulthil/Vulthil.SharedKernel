using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.Varig.Tests;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options), ISaveOutboxMessages
{
    public DbSet<OrderRecord> Orders => Set<OrderRecord>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<OrderRecord>();
        modelBuilder.ApplyOutbox();

        // SQLite cannot compare DateTimeOffset values, and the relay orders and filters the outbox by time.
        var utcConverter = new ValueConverter<DateTimeOffset, DateTime>(
            value => value.UtcDateTime,
            value => new DateTimeOffset(value, TimeSpan.Zero));
        var outboxMessage = modelBuilder.Entity<OutboxMessage>();
        outboxMessage.Property(message => message.OccurredOnUtc).HasConversion(utcConverter);
        outboxMessage.Property(message => message.ProcessedOnUtc).HasConversion(utcConverter);
        outboxMessage.Property(message => message.FailedOnUtc).HasConversion(utcConverter);
    }
}
