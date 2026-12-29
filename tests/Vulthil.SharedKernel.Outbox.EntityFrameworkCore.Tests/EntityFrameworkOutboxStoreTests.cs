using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Outbox.EntityFrameworkCore.Tests;

public sealed class EntityFrameworkOutboxStoreTests : BaseUnitTestCase
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    protected override async ValueTask InitializeAsyncCore()
    {
        await _connection.OpenAsync(CancellationToken);
        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync(CancellationToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task IsInTransactionIsTrueOnlyWhileTheContextHasATransaction()
    {
        // Arrange
        await using var context = NewContext();
        var store = NewStore(context);
        var before = store.IsInTransaction;

        // Act
        bool during;
        await using (await context.Database.BeginTransactionAsync(CancellationToken))
        {
            during = store.IsInTransaction;
        }

        // Assert
        before.ShouldBeFalse();
        during.ShouldBeTrue();
        store.IsInTransaction.ShouldBeFalse();
    }

    [Fact]
    public async Task DeadLettersAMessageAfterExhaustingRetries()
    {
        // Arrange
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        await store.RelayBatchAsync((_, _) => Task.FromResult<string?>("boom"), CancellationToken, maxRetries: 1);

        // Assert
        await using var verify = NewContext();
        var message = await verify.OutboxMessages.SingleAsync(CancellationToken);
        message.FailedOnUtc.ShouldNotBeNull();
        message.ProcessedOnUtc.ShouldBeNull();
        message.RetryCount.ShouldBe(1);
        message.Error.ShouldBe("boom");
    }

    [Fact]
    public async Task RecordingReturnsTheIdsOfTheMessagesItDeadLetters()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var failing = NewMessage(Guid.CreateVersion7(), baseTime);
        var succeeding = NewMessage(Guid.CreateVersion7(), baseTime.AddSeconds(1));
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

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
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync((_, _) => Task.FromResult<string?>("boom"), CancellationToken, maxRetries: 2);

        // Assert
        outcome.DeadLetteredIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task APendingMessageAtOrAboveALoweredRetryLimitIsDeadLetteredWhenItFailsAgain()
    {
        // Arrange
        var atTheLimit = NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        atTheLimit.RetryCount = 3;
        var aboveTheLimit = NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        aboveTheLimit.RetryCount = 4;
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(atTheLimit, aboveTheLimit);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync((_, _) => Task.FromResult<string?>("boom"), CancellationToken, maxRetries: 3);

        // Assert
        outcome.DeadLetteredIds.ShouldBe([atTheLimit.Id, aboveTheLimit.Id], ignoreOrder: true);
        await using var verify = NewContext();
        var rows = await verify.OutboxMessages.ToListAsync(CancellationToken);
        rows.ShouldAllBe(row => row.FailedOnUtc != null && row.ProcessedOnUtc == null && row.Error == "boom");
        rows.Single(row => row.Id == atTheLimit.Id).RetryCount.ShouldBe(4);
        rows.Single(row => row.Id == aboveTheLimit.Id).RetryCount.ShouldBe(5);
    }

    [Fact]
    public async Task RecordingAFailureOfAMessageThatIsNoLongerPendingChangesNothing()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var processed = NewMessage(Guid.CreateVersion7(), now, processedOnUtc: now);
        var deadLettered = NewMessage(Guid.CreateVersion7(), now, failedOnUtc: now);
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var deadLetteredIds = await store.RunRelayUnitAsync(
            (unit, token) => unit.RecordAsync([], [new(processed.Id, "late"), new(deadLettered.Id, "late")], maxRetries: 1, token),
            CancellationToken);

        // Assert
        deadLetteredIds.ShouldBeEmpty();
        await using var verify = NewContext();
        var rows = await verify.OutboxMessages.ToListAsync(CancellationToken);
        rows.ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
        rows.Single(row => row.Id == processed.Id).FailedOnUtc.ShouldBeNull();
    }

    [Fact]
    public async Task AFailedStepForgetsTheChangesItLeftPendingWhileASucceededStepSavesThem()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var failing = NewMessage(Guid.CreateVersion7(), baseTime);
        var succeeding = NewMessage(Guid.CreateVersion7(), baseTime.AddSeconds(1));
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(failing, succeeding);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);
        var leftOver = NewMessage(Guid.CreateVersion7(), baseTime.AddSeconds(2));
        var kept = NewMessage(Guid.CreateVersion7(), baseTime.AddSeconds(3));

        // Act
        var processed = await store.RelayBatchAsync((data, _) =>
        {
            if (data.Id == failing.Id)
            {
                context.OutboxMessages.Add(leftOver);
                return Task.FromResult<string?>("boom");
            }

            context.OutboxMessages.Add(kept);
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        await using var verify = NewContext();
        var ids = await verify.OutboxMessages.Select(message => message.Id).ToListAsync(CancellationToken);
        ids.ShouldBe([failing.Id, succeeding.Id, kept.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task DoesNotFetchADeadLetteredMessage()
    {
        // Arrange
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow, failedOnUtc: DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);
        var dispatched = new List<Guid>();

        // Act
        var processed = await store.RelayBatchAsync((data, _) =>
        {
            dispatched.Add(data.Id);
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(0);
        dispatched.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReturnsOnlyTheSuccessfullyDispatchedCountWhenTheBatchHasFailures()
    {
        // Arrange
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow));
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);
        var dispatchCount = 0;

        // Act
        var processed = await store.RelayBatchAsync((_, _) =>
        {
            dispatchCount++;
            return Task.FromResult<string?>(dispatchCount == 1 ? "boom" : null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
    }

    [Fact]
    public async Task FetchesMessagesOrderedByOccurredOnThenId()
    {
        // Arrange
        var occurredOn = DateTimeOffset.UtcNow;
        var first = new Guid("00000000-0000-0000-0000-000000000001");
        var second = new Guid("00000000-0000-0000-0000-000000000002");
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(second, occurredOn));
        seed.OutboxMessages.Add(NewMessage(first, occurredOn));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);
        var dispatched = new List<Guid>();

        // Act
        await store.RelayBatchAsync((data, _) =>
        {
            dispatched.Add(data.Id);
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        dispatched.ShouldBe([first, second]);
    }

    [Fact]
    public async Task RecordsEachMessageOutcomeIndividuallyWhenABatchHasAFailure()
    {
        // Arrange
        var failing = new Guid("00000000-0000-0000-0000-000000000001");
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(failing, DateTimeOffset.UtcNow));
        seed.OutboxMessages.Add(NewMessage(new Guid("00000000-0000-0000-0000-000000000002"), DateTimeOffset.UtcNow));
        seed.OutboxMessages.Add(NewMessage(new Guid("00000000-0000-0000-0000-000000000003"), DateTimeOffset.UtcNow));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var processed = await store.RelayBatchAsync(
            (data, _) => Task.FromResult<string?>(data.Id == failing ? "boom" : null),
            CancellationToken);

        // Assert
        processed.ShouldBe(2);
        await using var verify = NewContext();
        var failed = await verify.OutboxMessages.SingleAsync(message => message.Id == failing, CancellationToken);
        failed.ProcessedOnUtc.ShouldBeNull();
        failed.FailedOnUtc.ShouldBeNull();
        failed.RetryCount.ShouldBe(1);
        failed.Error.ShouldBe("boom");
        var succeeded = await verify.OutboxMessages.Where(message => message.Id != failing).ToListAsync(CancellationToken);
        succeeded.Count.ShouldBe(2);
        foreach (var message in succeeded)
        {
            message.ProcessedOnUtc.ShouldNotBeNull();
            message.FailedOnUtc.ShouldBeNull();
            message.RetryCount.ShouldBe(0);
            message.Error.ShouldBeNull();
        }
    }

    [Fact]
    public async Task DeleteProcessedRemovesOldTerminalRowsButKeepsRecentAndPending()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        await using var seed = NewContext();
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), now.AddDays(-10), processedOnUtc: now.AddDays(-10)));
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), now.AddDays(-10), failedOnUtc: now.AddDays(-10)));
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), now.AddDays(-1), processedOnUtc: now.AddDays(-1)));
        seed.OutboxMessages.Add(NewMessage(Guid.CreateVersion7(), now));
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(2);
        await using var verify = NewContext();
        var remaining = await verify.OutboxMessages.ToListAsync(CancellationToken);
        remaining.Count.ShouldBe(2);
        remaining.ShouldContain(message => message.ProcessedOnUtc == null);
        remaining.ShouldContain(message => message.ProcessedOnUtc >= now.AddDays(-7));
    }

    [Fact]
    public async Task DeleteProcessedKeepsADeadLetteredRowNewerThanTheDeadLetteredCutoff()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var processed = NewMessage(Guid.CreateVersion7(), now.AddDays(-10), processedOnUtc: now.AddDays(-10));
        var deadLettered = NewMessage(Guid.CreateVersion7(), now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-30), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewContext();
        var remaining = await verify.OutboxMessages.ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(deadLettered.Id);
    }

    [Fact]
    public async Task DeleteProcessedRemovesADeadLetteredRowOlderThanTheDeadLetteredCutoff()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var processed = NewMessage(Guid.CreateVersion7(), now.AddDays(-10), processedOnUtc: now.AddDays(-10));
        var deadLettered = NewMessage(Guid.CreateVersion7(), now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(processed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-30), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewContext();
        var remaining = await verify.OutboxMessages.ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(processed.Id);
    }

    [Fact]
    public async Task DeleteProcessedKeepsADeadLetteredRowThatBecomesPendingBeforeTheDelete()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        var replayed = NewDeadLetter(now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        var deadLettered = NewDeadLetter(now.AddDays(-10), failedOnUtc: now.AddDays(-10));
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(replayed, deadLettered);
        await seed.SaveChangesAsync(CancellationToken);
        var replayBeforeDelete = new BeforeDeleteInterceptor(async () =>
        {
            await using var other = NewContext();
            await NewStore(other).ResetDeadLetteredAsync([replayed.Id], CancellationToken);
        });
        await using var context = NewContext(replayBeforeDelete);
        var store = NewStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(now.AddDays(-7), now.AddDays(-7), batchSize: 100, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        await using var verify = NewContext();
        var remaining = await verify.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
        remaining.ShouldHaveSingleItem().Id.ShouldBe(replayed.Id);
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
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(second, first, third, failedAfterTheCutoff);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var reset = await store.ResetDeadLetteredAsync(now, batchSize: 2, CancellationToken);

        // Assert
        reset.ShouldBe(2);
        await using var verify = NewContext();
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
        var retried = NewMessage(Guid.CreateVersion7(), now);
        retried.RetryCount = 2;
        var processed = NewMessage(Guid.CreateVersion7(), now);
        processed.ProcessedOnUtc = now;
        await using var seed = NewContext();
        seed.OutboxMessages.AddRange(deadLettered, otherDeadLettered, retried, processed);
        await seed.SaveChangesAsync(CancellationToken);
        await using var context = NewContext();
        var store = NewStore(context);

        // Act
        var reset = await store.ResetDeadLetteredAsync([deadLettered.Id, retried.Id, processed.Id, Guid.NewGuid()], CancellationToken);

        // Assert
        reset.ShouldBe(1);
        await using var verify = NewContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToDictionaryAsync(message => message.Id, CancellationToken);
        rows[deadLettered.Id].FailedOnUtc.ShouldBeNull();
        rows[deadLettered.Id].RetryCount.ShouldBe(0);
        rows[otherDeadLettered.Id].FailedOnUtc.ShouldNotBeNull();
        rows[retried.Id].RetryCount.ShouldBe(2);
        rows[processed.Id].ProcessedOnUtc.ShouldNotBeNull();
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

    private static EntityFrameworkOutboxStore<TestDbContext> NewStore(TestDbContext context) =>
        new(context, TimeProvider.System);

    private static OutboxMessage NewMessage(Guid id, DateTimeOffset occurredOn, DateTimeOffset? failedOnUtc = null, DateTimeOffset? processedOnUtc = null) => new()
    {
        Id = id,
        Type = "Test",
        Content = "{}",
        OccurredOnUtc = occurredOn,
        Destination = OutboxDestination.DomainEvent,
        FailedOnUtc = failedOnUtc,
        ProcessedOnUtc = processedOnUtc,
    };

    private TestDbContext NewContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(_connection).AddInterceptors(interceptors).Options);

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

    public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ArgumentNullException.ThrowIfNull(modelBuilder);
            modelBuilder.ApplyOutbox();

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
