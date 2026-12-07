using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Vulthil.SharedKernel.Infrastructure.Data;
using Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Infrastructure.Relational.Tests;

public sealed class RelationalOutboxStoreTests : BaseUnitTestCase
{
    private readonly SqliteConnection _plainConnection = new("DataSource=:memory:");
    private readonly SqliteConnection _unitOfWorkConnection = new("DataSource=:memory:");

    protected override async ValueTask InitializeAsyncCore()
    {
        await _plainConnection.OpenAsync(CancellationToken);
        await using var plain = NewPlainContext();
        await plain.Database.EnsureCreatedAsync(CancellationToken);

        await _unitOfWorkConnection.OpenAsync(CancellationToken);
        await using var unitOfWork = NewUnitOfWorkContext();
        await unitOfWork.Database.EnsureCreatedAsync(CancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _plainConnection.DisposeAsync();
        await _unitOfWorkConnection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task ARelayUnitOpensATransactionAndRelaysMessagesWhenContextDoesNotImplementUnitOfWork()
    {
        // Arrange
        await using var seed = NewPlainContext();
        seed.OutboxMessages.Add(NewMessage());
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
        var inTransaction = false;

        // Act
        var processed = await store.RelayBatchAsync((_, _) =>
        {
            inTransaction = context.Database.CurrentTransaction is not null;
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        inTransaction.ShouldBeTrue();
        await using var verify = NewPlainContext();
        var message = await verify.OutboxMessages.SingleAsync(CancellationToken);
        message.ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task ARelayUnitOpensATransactionAndRelaysMessagesWhenContextImplementsUnitOfWork()
    {
        // Arrange
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.Add(NewMessage());
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var processed = await store.RelayBatchAsync((_, _) => Task.FromResult<string?>(null), CancellationToken);

        // Assert
        processed.ShouldBe(1);
        await using var verify = NewUnitOfWorkContext();
        var message = await verify.OutboxMessages.SingleAsync(CancellationToken);
        message.ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task AFailedStepIsRolledBackToItsSavepointSoWhatItSavedDoesNotCommit()
    {
        // Arrange
        var failing = NewMessage();
        var succeeding = NewMessage();
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);
        var savedThenFailed = NewMessage();
        var kept = NewMessage();

        // Act
        var processed = await store.RelayBatchAsync(async (data, token) =>
        {
            if (data.Id == failing.Id)
            {
                context.OutboxMessages.Add(savedThenFailed);
                await context.SaveChangesAsync(token);
                return "boom";
            }

            context.OutboxMessages.Add(kept);
            return null;
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        await using var verify = NewUnitOfWorkContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.Select(row => row.Id).ShouldBe([failing.Id, succeeding.Id, kept.Id], ignoreOrder: true);
        rows.Single(row => row.Id == failing.Id).RetryCount.ShouldBe(1);
        rows.Single(row => row.Id == succeeding.Id).ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task AFailedSaveInOneStepDoesNotFailTheNextStep()
    {
        // Arrange
        var existing = NewMessage();
        existing.ProcessedOnUtc = DateTimeOffset.UtcNow;
        var failing = NewMessage();
        var succeeding = NewMessage();
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.AddRange(existing, failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var processed = await store.RelayBatchAsync(async (data, token) =>
        {
            context.OutboxMessages.Add(data.Id == failing.Id ? NewMessage(existing.Id) : NewMessage());
            await context.SaveChangesAsync(token);
            return null;
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        await using var verify = NewUnitOfWorkContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.Single(row => row.Id == failing.Id).RetryCount.ShouldBe(1);
        rows.Single(row => row.Id == succeeding.Id).ProcessedOnUtc.ShouldNotBeNull();
        rows.Count.ShouldBe(4);
    }

    [Fact]
    public async Task RecordingReturnsTheIdsOfTheMessagesItDeadLetters()
    {
        // Arrange
        var failing = NewMessage();
        var succeeding = NewMessage();
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync(
            (data, _) => Task.FromResult<string?>(data.Id == failing.Id ? "boom" : null),
            CancellationToken,
            maxRetries: 1);

        // Assert
        outcome.Relayed.ShouldBe(1);
        outcome.DeadLetteredIds.ShouldBe([failing.Id]);
    }

    [Fact]
    public async Task RecordingAFailureBelowTheRetryLimitReturnsNoDeadLetteredIds()
    {
        // Arrange
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.Add(NewMessage());
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync((_, _) => Task.FromResult<string?>("boom"), CancellationToken, maxRetries: 2);

        // Assert
        outcome.DeadLetteredIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteProcessedKeepsADeadLetteredRowNewerThanTheDeadLetteredCutoff()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var processed = NewMessage();
        processed.ProcessedOnUtc = now.AddDays(-10);
        var deadLettered = NewMessage();
        deadLettered.FailedOnUtc = now.AddDays(-10);
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-30), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewUnitOfWorkContext();
        var remaining = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(deadLettered.Id);
    }

    [Fact]
    public async Task DeleteProcessedRemovesADeadLetteredRowOlderThanTheDeadLetteredCutoff()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var processed = NewMessage();
        processed.ProcessedOnUtc = now.AddDays(-10);
        var deadLettered = NewMessage();
        deadLettered.FailedOnUtc = now.AddDays(-10);
        await using var seed = NewUnitOfWorkContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewUnitOfWorkContext();
        var store = NewUnitOfWorkStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-30), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewUnitOfWorkContext();
        var remaining = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(processed.Id);
    }

    private static OutboxMessage NewMessage(Guid id) => new()
    {
        Id = id,
        Type = "Test",
        Content = "{}",
        OccurredOnUtc = DateTimeOffset.UtcNow,
        Destination = OutboxDestination.DomainEvent,
    };

    private static OutboxMessage NewMessage() => new()
    {
        Id = Guid.CreateVersion7(),
        Type = "Test",
        Content = "{}",
        OccurredOnUtc = DateTimeOffset.UtcNow,
        Destination = OutboxDestination.DomainEvent,
    };

    private static RelationalOutboxStore<PlainDbContext> NewPlainStore(PlainDbContext context) =>
        new(context, TimeProvider.System);

    private static RelationalOutboxStore<UnitOfWorkDbContext> NewUnitOfWorkStore(UnitOfWorkDbContext context) =>
        new(context, TimeProvider.System);

    private PlainDbContext NewPlainContext() => new(new DbContextOptionsBuilder<PlainDbContext>().UseSqlite(_plainConnection).Options);

    private UnitOfWorkDbContext NewUnitOfWorkContext() => new(new DbContextOptionsBuilder<UnitOfWorkDbContext>().UseSqlite(_unitOfWorkConnection).Options);

    private static void ConfigureOutboxDateConversions(ModelBuilder modelBuilder)
    {
        var utcConverter = new ValueConverter<DateTimeOffset, DateTime>(
            value => value.UtcDateTime,
            value => new DateTimeOffset(value, TimeSpan.Zero));

        var entity = modelBuilder.Entity<OutboxMessage>();
        entity.Property(message => message.OccurredOnUtc).HasConversion(utcConverter);
        entity.Property(message => message.ProcessedOnUtc).HasConversion(utcConverter);
        entity.Property(message => message.FailedOnUtc).HasConversion(utcConverter);
    }

    public sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            modelBuilder.ApplyOutbox();
            ConfigureOutboxDateConversions(modelBuilder);
        }
    }

    public sealed class UnitOfWorkDbContext(DbContextOptions<UnitOfWorkDbContext> options) : BaseDbContext(options)
    {
        protected override Assembly? ConfigurationAssembly => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyOutbox();
            ConfigureOutboxDateConversions(modelBuilder);
        }
    }
}
