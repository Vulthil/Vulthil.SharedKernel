using Microsoft.EntityFrameworkCore;
using Vulthil.SharedKernel.Infrastructure.SqlServer;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// SQL Server-mapped context for the provider outbox tests: the SQL Server-optimized outbox mapping plus the
/// <see cref="OutboxProbe"/> aggregate whose domain events feed the capture interceptor.
/// </summary>
public sealed class SqlServerOutboxDbContext(DbContextOptions<SqlServerOutboxDbContext> options) : DbContext(options), ISaveOutboxMessages
{
    public DbSet<OutboxProbe> Probes => Set<OutboxProbe>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplySqlServerOutbox();
        modelBuilder.Entity<OutboxProbe>(entity => entity.HasKey(probe => probe.Id));
    }
}

/// <summary>
/// SQL Server-mapped context whose outbox table and columns are renamed to snake_case after the SQL Server-optimized
/// outbox mapping, proving the relay fetch and the pending-message index filter follow a model that does not use the
/// default identifiers.
/// </summary>
public sealed class RenamedSqlServerOutboxDbContext(DbContextOptions<RenamedSqlServerOutboxDbContext> options) : DbContext(options), ISaveOutboxMessages
{
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplySqlServerOutbox();
        OutboxTableRenames.Apply(modelBuilder);
    }
}
