using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Relational;
using Vulthil.SharedKernel.Infrastructure.Npgsql;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.TestHost.Probes;

namespace Vulthil.TestHost.Data;

/// <summary>
/// The host's database context: probe side effects plus the outbox and the relational inbox, so the integration tests
/// can observe both pipelines against a real PostgreSQL database. It derives from <see cref="DbContext"/> directly:
/// <c>AddDbContext</c> gives the host its unit of work.
/// </summary>
public sealed class TestHostDbContext(DbContextOptions<TestHostDbContext> options) : DbContext(options), ISaveOutboxMessages, ISaveInboxMessages
{
    public DbSet<ProbeSideEffect> ProbeSideEffects => Set<ProbeSideEffect>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TestHostDbContext).Assembly);
        modelBuilder.ApplyNpgsqlOutbox();
        modelBuilder.ApplyRelationalInbox();
    }
}

internal sealed class ProbeSideEffectConfiguration : IEntityTypeConfiguration<ProbeSideEffect>
{
    public void Configure(EntityTypeBuilder<ProbeSideEffect> builder)
    {
        builder.HasKey(sideEffect => sideEffect.Id);
        builder.HasIndex(sideEffect => sideEffect.ProbeId);
    }
}

public sealed class TestHostDbContextFactory : IDesignTimeDbContextFactory<TestHostDbContext>
{
    public TestHostDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<TestHostDbContext>();

#pragma warning disable S2068 // Credentials should not be hard-coded
        optionsBuilder.UseNpgsql(
            "Host=localhost;Port=5432;Database=__dummy__;Username=__dummy__;Password=__dummy__;Pooling=false",
            o => o.ExecutionStrategy(d => new NonRetryingExecutionStrategy(d)));
#pragma warning restore S2068 // Credentials should not be hard-coded

        return new TestHostDbContext(optionsBuilder.Options);
    }
}
