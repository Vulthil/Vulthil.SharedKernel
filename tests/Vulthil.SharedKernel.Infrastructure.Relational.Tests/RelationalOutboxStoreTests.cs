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
    public async Task AStepThatEndedTheTransactionReportsItsOwnErrorFirst()
    {
        // Arrange
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
        var stepException = new InvalidOperationException("The handler failed.");

        // Act
        var reported = await Should.ThrowAsync<OutboxTransactionEndedException>(() => store.RunRelayUnitAsync(async (unit, token) =>
        {
            await unit.RunStepAsync(async stepToken =>
            {
                await context.Database.ExecuteSqlRawAsync("ROLLBACK", stepToken);
                throw stepException;
            }, token);

            return 0;
        }, CancellationToken));

        // Assert
        var aggregate = reported.InnerException.ShouldBeOfType<AggregateException>();
        aggregate.InnerExceptions.Count.ShouldBe(2);
        aggregate.InnerExceptions[0].ShouldBeSameAs(stepException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepThatEndedTheTransactionStopsTheBatchAndCountsOnlyAgainstItsOwnMessage(bool stepFails)
    {
        // Arrange
        var before = NewMessage();
        var ending = NewMessage();
        var after = NewMessage();
        await SeedAsync(before, ending, after);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
        var savedBeforeTheEnd = NewMessage();
        var dispatched = new List<Guid>();

        // Act
        var relayed = await store.RelayBatchAsync(async (data, token) =>
        {
            dispatched.Add(data.Id);
            if (data.Id != ending.Id)
            {
                context.OutboxMessages.Add(savedBeforeTheEnd);
                return null;
            }

            await context.Database.ExecuteSqlRawAsync("ROLLBACK", token);
            return stepFails ? "boom" : null;
        }, CancellationToken);

        // Assert
        relayed.ShouldBe(0);
        dispatched.ShouldBe([before.Id, ending.Id]);
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.Select(row => row.Id).ShouldBe([before.Id, ending.Id, after.Id], ignoreOrder: true);
        rows.ShouldAllBe(row => row.ProcessedOnUtc == null);
        rows.Single(row => row.Id == ending.Id).RetryCount.ShouldBe(1);
        rows.Where(row => row.Id != ending.Id).ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
    }

    [Fact]
    public async Task AStepThatCompletedTheTransactionThroughEfCoreStopsTheBatch()
    {
        // Arrange
        var completing = NewMessage();
        var after = NewMessage();
        await SeedAsync(completing, after);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);
        var dispatched = new List<Guid>();

        // Act
        var relayed = await store.RelayBatchAsync(async (data, token) =>
        {
            dispatched.Add(data.Id);
            await context.Database.CommitTransactionAsync(token);
            return null;
        }, CancellationToken);

        // Assert
        relayed.ShouldBe(0);
        dispatched.ShouldBe([completing.Id]);
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.ShouldAllBe(row => row.ProcessedOnUtc == null);
        rows.Single(row => row.Id == completing.Id).RetryCount.ShouldBe(1);
        rows.Single(row => row.Id == after.Id).RetryCount.ShouldBe(0);
    }

    [Fact]
    public async Task RecordingAFailureOfAMessageThatIsNoLongerPendingChangesNothing()
    {
        // Arrange
        var processed = NewMessage();
        processed.ProcessedOnUtc = DateTimeOffset.UtcNow;
        var deadLettered = NewMessage();
        deadLettered.FailedOnUtc = DateTimeOffset.UtcNow;
        await SeedAsync(processed, deadLettered);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var deadLetteredIds = await store.RunRelayUnitAsync(
            (unit, token) => unit.RecordAsync([], [new(processed.Id, "late"), new(deadLettered.Id, "late")], maxRetries: 1, token),
            CancellationToken);

        // Assert
        deadLetteredIds.ShouldBeEmpty();
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        rows.ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
        rows.Single(row => row.Id == processed.Id).FailedOnUtc.ShouldBeNull();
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
    public async Task APendingMessageAtOrAboveALoweredRetryLimitIsDeadLetteredWhenItFailsAgain()
    {
        // Arrange
        var atTheLimit = NewMessage();
        atTheLimit.RetryCount = 3;
        var aboveTheLimit = NewMessage();
        aboveTheLimit.RetryCount = 4;
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(atTheLimit, aboveTheLimit);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewPlainContext();
        var store = NewPlainStore(context);

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync((_, _) => Task.FromResult<string?>("boom"), CancellationToken, maxRetries: 3);

        // Assert
        outcome.DeadLetteredIds.ShouldBe([atTheLimit.Id, aboveTheLimit.Id], ignoreOrder: true);
        await using var verify = NewPlainContext();
        var rows = await verify.OutboxMessages.ToListAsync(CancellationToken);
        rows.ShouldAllBe(row => row.FailedOnUtc != null && row.ProcessedOnUtc == null && row.Error == "boom");
        rows.Single(row => row.Id == atTheLimit.Id).RetryCount.ShouldBe(4);
        rows.Single(row => row.Id == aboveTheLimit.Id).RetryCount.ShouldBe(5);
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

    private async Task SeedAsync(params OutboxMessage[] messages)
    {
        await using var seed = NewPlainContext();
        seed.OutboxMessages.AddRange(messages);
        await seed.SaveChangesAsync(CancellationToken);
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
