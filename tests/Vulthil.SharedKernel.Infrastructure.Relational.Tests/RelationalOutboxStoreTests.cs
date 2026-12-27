using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Vulthil.SharedKernel.Infrastructure.Relational.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Infrastructure.Relational.Tests;

public sealed class RelationalOutboxStoreTests : BaseUnitTestCase
{
    private readonly SqliteConnection _plainConnection = new("DataSource=:memory:");

    protected override async ValueTask InitializeAsyncCore()
    {
        await _plainConnection.OpenAsync(CancellationToken);
        await using var plain = NewPlainContext();
        await plain.Database.EnsureCreatedAsync(CancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _plainConnection.DisposeAsync();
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
    public async Task AFailedStepIsRolledBackToItsSavepointSoWhatItSavedDoesNotCommit()
    {
        // Arrange
        var failing = NewMessage();
        var succeeding = NewMessage();
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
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
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.Select(row => row.Id).ShouldBe([failing.Id, succeeding.Id, kept.Id], ignoreOrder: true);
        rows.Single(row => row.Id == failing.Id).RetryCount.ShouldBe(1);
        rows.Single(row => row.Id == succeeding.Id).ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task AFailedStepThatEndedTheTransactionReportsItsOwnErrorTogetherWithTheFailedRollback()
    {
        // Arrange
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
        var stepException = new InvalidOperationException("The handler failed.");
        AggregateException? reported = null;

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => store.RunRelayUnitAsync(async (unit, token) =>
        {
            reported = await Should.ThrowAsync<AggregateException>(() => unit.RunStepAsync(async stepToken =>
            {
                await context.Database.ExecuteSqlRawAsync("ROLLBACK", stepToken);
                throw stepException;
            }, token));

            return 0;
        }, CancellationToken));

        // Assert
        var aggregate = reported.ShouldNotBeNull();
        aggregate.Message.ShouldContain("The handler failed.");
        aggregate.InnerExceptions.Count.ShouldBe(2);
        aggregate.InnerExceptions[0].ShouldBeSameAs(stepException);
    }

    [Fact]
    public async Task AFailedSaveInOneStepDoesNotFailTheNextStep()
    {
        // Arrange
        var existing = NewMessage();
        existing.ProcessedOnUtc = DateTimeOffset.UtcNow;
        var failing = NewMessage();
        var succeeding = NewMessage();
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(existing, failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var processed = await store.RelayBatchAsync(async (data, token) =>
        {
            context.OutboxMessages.Add(data.Id == failing.Id ? NewMessage(existing.Id) : NewMessage());
            await context.SaveChangesAsync(token);
            return null;
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        await using var verify = NewPlainContext();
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
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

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
        await using var seed = NewPlainContext();
        seed.OutboxMessages.Add(NewMessage());
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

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
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-30), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewPlainContext();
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
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-30), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewPlainContext();
        var remaining = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(processed.Id);
    }

    [Fact]
    public async Task ResetDeadLetteredMakesTheOldestDeadLetteredRowsUpToTheCutoffPendingAgain()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var second = NewDeadLetter(now.AddHours(-2), failedOnUtc: now.AddHours(-1));
        var first = NewDeadLetter(now.AddHours(-3), failedOnUtc: now.AddHours(-1));
        var third = NewDeadLetter(now.AddHours(-1), failedOnUtc: now.AddHours(-1));
        var failedAfterTheCutoff = NewDeadLetter(now.AddHours(-4), failedOnUtc: now.AddMinutes(1));
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(second, first, third, failedAfterTheCutoff);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var reset = await store.ResetDeadLetteredAsync(now, batchSize: 2, CancellationToken);

        // Assert
        reset.ShouldBe(2);
        await using var verify = NewPlainContext();
        var pending = await verify.OutboxMessages.AsNoTracking().Where(message => message.FailedOnUtc == null).ToListAsync(CancellationToken);
        pending.Select(message => message.Id).ShouldBe([first.Id, second.Id], ignoreOrder: true);
        pending.ShouldAllBe(message => message.RetryCount == 0 && message.ProcessedOnUtc == null);
    }

    [Fact]
    public async Task ResetDeadLetteredByIdChangesOnlyTheGivenRowsThatAreDeadLettered()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var deadLettered = NewDeadLetter(now, failedOnUtc: now);
        var otherDeadLettered = NewDeadLetter(now, failedOnUtc: now);
        var retried = NewMessage();
        retried.RetryCount = 2;
        var processed = NewMessage();
        processed.ProcessedOnUtc = now;
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(deadLettered, otherDeadLettered, retried, processed);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var reset = await store.ResetDeadLetteredAsync([deadLettered.Id, retried.Id, processed.Id, Guid.NewGuid()], CancellationToken);

        // Assert
        reset.ShouldBe(1);
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToDictionaryAsync(message => message.Id, CancellationToken);
        rows[deadLettered.Id].FailedOnUtc.ShouldBeNull();
        rows[deadLettered.Id].RetryCount.ShouldBe(0);
        rows[otherDeadLettered.Id].FailedOnUtc.ShouldNotBeNull();
        rows[retried.Id].RetryCount.ShouldBe(2);
        rows[processed.Id].ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task DeleteProcessedKeepsADeadLetteredRowThatBecomesPendingBeforeTheDelete()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var replayed = NewDeadLetter(now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        var deadLettered = NewDeadLetter(now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(replayed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        var replayBeforeDelete = new BeforeDeleteInterceptor(async () =>
        {
            await using var other = NewPlainContext();
            await NewPlainStore(other).ResetDeadLetteredAsync([replayed.Id], CancellationToken);
        });
        await using var context = NewPlainContext(replayBeforeDelete);
        var store = NewPlainStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewPlainContext();
        var remaining = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(replayed.Id);
    }

    private static OutboxMessage NewDeadLetter(DateTimeOffset occurredOnUtc, DateTimeOffset failedOnUtc) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = "Test",
        Content = "{}",
        OccurredOnUtc = occurredOnUtc,
        Destination = OutboxDestination.DomainEvent,
        FailedOnUtc = failedOnUtc,
        RetryCount = 5,
    };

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

    private PlainDbContext NewPlainContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<PlainDbContext>().UseSqlite(_plainConnection).AddInterceptors(interceptors).Options);

    private sealed class BeforeDeleteInterceptor(Func<Task> beforeDelete) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE", StringComparison.Ordinal))
            {
                await beforeDelete();
            }

            return result;
        }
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
    }
}
