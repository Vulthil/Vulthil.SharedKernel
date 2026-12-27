using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Inbox;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Relational;
using Vulthil.SharedKernel.Infrastructure;
using Vulthil.SharedKernel.Infrastructure.SqlServer;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Exercises the relational inbox against a real SQL Server: two deliveries of one message that run at the same time, a
/// later redelivery, keys that differ only in case under the binary collation the documentation recommends, and the
/// retention delete.
/// </summary>
public sealed class SqlServerInboxIntegrationTests(SqlServerInboxIntegrationTests.InboxHostFixture fixture)
    : BaseUnitTestCase, IClassFixture<SqlServerInboxIntegrationTests.InboxHostFixture>
{
    protected override async ValueTask DisposeAsyncCore()
    {
        await fixture.ResetOutboxStateAsync(CancellationToken);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task ConcurrentDeliveriesOfOneMessageCommitTheConsumersWritesOnce()
    {
        // Arrange
        using var bothConsumersRun = new Barrier(participantCount: 2);

        // Act
        var results = await Task.WhenAll(
            Task.Run(() => DeliverAsync("message-1", () => bothConsumersRun.SignalAndWait(TimeSpan.FromSeconds(30), CancellationToken)), CancellationToken),
            Task.Run(() => DeliverAsync("message-1", () => bothConsumersRun.SignalAndWait(TimeSpan.FromSeconds(30), CancellationToken)), CancellationToken));

        // Assert
        results.ShouldBe([true, false], ignoreOrder: true);
        (await CountProbesAsync()).ShouldBe(1);
        (await QueryMarkersAsync()).ShouldBe(["message-1"]);
    }

    [Fact]
    public async Task ARedeliveryAfterTheCommitDoesNotRunTheConsumer()
    {
        // Arrange
        await DeliverAsync("message-1");

        // Act
        var processed = await DeliverAsync("message-1");

        // Assert
        processed.ShouldBeFalse();
        (await CountProbesAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task KeysThatDifferOnlyInCaseAreDifferentMessagesUnderABinaryCollation()
    {
        // Arrange
        await DeliverAsync("order-Ab1");

        // Act
        var processed = await DeliverAsync("order-aB1");

        // Assert
        processed.ShouldBeTrue();
        (await QueryMarkersAsync()).ShouldBe(["order-Ab1", "order-aB1"], ignoreOrder: true);
    }

    [Fact]
    public async Task RetentionDeleteRemovesAtMostBatchSizeOldMarkersPerCall()
    {
        // Arrange
        var processedOnUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var cutoff = processedOnUtc.AddDays(1);
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
        context.InboxMessages.AddRange(Enumerable.Range(0, 3).Select(index => new InboxMessage { MessageId = $"old-{index}", ProcessedOnUtc = processedOnUtc }));
        context.InboxMessages.Add(new InboxMessage { MessageId = "new", ProcessedOnUtc = cutoff });
        await context.SaveChangesAsync(CancellationToken);
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().ShouldBeAssignableTo<IInboxRetentionStore>().ShouldNotBeNull();

        // Act
        var firstSweep = await store.DeleteProcessedAsync(cutoff, 2, CancellationToken);
        var secondSweep = await store.DeleteProcessedAsync(cutoff, 2, CancellationToken);
        var thirdSweep = await store.DeleteProcessedAsync(cutoff, 2, CancellationToken);

        // Assert
        firstSweep.ShouldBe(2);
        secondSweep.ShouldBe(1);
        thirdSweep.ShouldBe(0);
        (await QueryMarkersAsync()).ShouldBe(["new"]);
    }

    private async Task<bool> DeliverAsync(string idempotencyKey, Action? whileTheConsumerRuns = null)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<InboxDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        return await store.ProcessAsync(
            idempotencyKey,
            new Mock<IMessageContext>().Object,
            async () =>
            {
                whileTheConsumerRuns?.Invoke();
                context.Probes.Add(new OutboxProbe(Guid.CreateVersion7()));
                await context.SaveChangesAsync(CancellationToken);
            },
            CancellationToken);
    }

    private async Task<int> CountProbesAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InboxDbContext>().Probes.CountAsync(CancellationToken);
    }

    private async Task<List<string>> QueryMarkersAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InboxDbContext>().InboxMessages.Select(marker => marker.MessageId).ToListAsync(CancellationToken);
    }

    public sealed class InboxDbContext(DbContextOptions<InboxDbContext> options) : DbContext(options), ISaveOutboxMessages, ISaveInboxMessages
    {
        public DbSet<OutboxProbe> Probes => Set<OutboxProbe>();

        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplySqlServerOutbox();
            modelBuilder.ApplyRelationalInbox();
            modelBuilder.Entity<InboxMessage>().Property(marker => marker.MessageId).UseCollation("Latin1_General_100_BIN2");
            modelBuilder.Entity<OutboxProbe>(entity => entity.HasKey(probe => probe.Id));
        }
    }

    public sealed class InboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<InboxDbContext>(containerHost)
    {
        protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
            host.Containers.OfType<SqlServerTestContainer>().Single();

        protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey)
        {
            builder.AddDbContext<InboxDbContext>(database => database
                .UseSqlServer(connectionStringKey)
                .EnableOutboxProcessing());
            builder.Services.AddRelationalInbox<InboxDbContext>();
        }

        protected override async Task ResetAdditionalStateAsync(InboxDbContext context, CancellationToken cancellationToken)
        {
            await context.Probes.ExecuteDeleteAsync(cancellationToken);
            await context.InboxMessages.ExecuteDeleteAsync(cancellationToken);
        }
    }
}
