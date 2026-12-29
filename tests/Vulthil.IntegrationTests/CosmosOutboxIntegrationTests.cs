using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Infrastructure.Cosmos.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Exercises the Cosmos outbox store against the real emulator on a container created by <c>EnsureCreated</c> with
/// default indexing — the stock setup every consumer gets. This settles at runtime whether the relay fetch works on
/// such a container, and covers the base store's failure recording and retention paths on a non-relational provider.
/// </summary>
public sealed class CosmosOutboxIntegrationTests(CosmosWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<CosmosWebApplicationFactory>
{
    [Fact]
    public async Task RelayFetchesDispatchesAndMarksCapturedMessagesOnAStockContainer()
    {
        // Arrange
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var first = NewMessage(baseTime);
        var second = NewMessage(baseTime.AddSeconds(1));
        await SeedAsync([second, first]);
        await using var relayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        processed.ShouldBe(2);
        dispatched.Select(message => message.Id).ShouldBe(new[] { first.Id, second.Id });
        var rows = await QueryMessagesAsync();
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(row => row.ProcessedOnUtc != null);
    }

    [Fact]
    public async Task FailuresIncrementRetryCountAndDeadLetterAtMaxRetriesThroughTheBaseUpdatePath()
    {
        // Arrange
        var message = NewMessage(DateTimeOffset.UtcNow);
        await SeedAsync([message]);
        await using var relayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());
        var dispatchedAfterDeadLetter = new List<OutboxMessageData>();

        // Act
        var firstBatch = await store.RelayBatchWithOutcomeAsync(FailingDispatch("first failure"), CancellationToken, maxRetries: 2);
        var afterFirst = await QuerySingleMessageAsync();
        var secondBatch = await store.RelayBatchWithOutcomeAsync(FailingDispatch("second failure"), CancellationToken, maxRetries: 2);
        var afterSecond = await QuerySingleMessageAsync();
        await store.RelayBatchAsync(RecordingDispatch(dispatchedAfterDeadLetter), CancellationToken, maxRetries: 2);

        // Assert
        firstBatch.Relayed.ShouldBe(0);
        firstBatch.DeadLetteredIds.ShouldBeEmpty();
        afterFirst.RetryCount.ShouldBe(1);
        afterFirst.Error.ShouldBe("first failure");
        afterFirst.ProcessedOnUtc.ShouldBeNull();
        afterFirst.FailedOnUtc.ShouldBeNull();
        secondBatch.Relayed.ShouldBe(0);
        secondBatch.DeadLetteredIds.ShouldBe([message.Id]);
        afterSecond.RetryCount.ShouldBe(2);
        afterSecond.Error.ShouldBe("second failure");
        afterSecond.ProcessedOnUtc.ShouldBeNull();
        afterSecond.FailedOnUtc.ShouldNotBeNull();
        dispatchedAfterDeadLetter.ShouldBeEmpty();
    }

    [Fact]
    public async Task APendingMessageAtOrAboveALoweredRetryLimitIsRelayedOnceMoreAndDeadLetteredWhenThatFails()
    {
        // Arrange
        var failing = NewMessage(DateTimeOffset.UtcNow);
        failing.RetryCount = 3;
        var succeeding = NewMessage(DateTimeOffset.UtcNow);
        succeeding.RetryCount = 4;
        await SeedAsync([failing, succeeding]);
        await using var relayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());

        // Act
        var outcome = await store.RelayBatchWithOutcomeAsync(
            (message, _) => Task.FromResult<string?>(message.Id == failing.Id ? "boom" : null),
            CancellationToken,
            maxRetries: 3);

        // Assert
        outcome.Relayed.ShouldBe(1);
        outcome.DeadLetteredIds.ShouldBe([failing.Id]);
        var rows = await QueryMessagesAsync();
        var deadLettered = rows.Single(row => row.Id == failing.Id);
        deadLettered.FailedOnUtc.ShouldNotBeNull();
        deadLettered.RetryCount.ShouldBe(4);
        deadLettered.Error.ShouldBe("boom");
        var delivered = rows.Single(row => row.Id == succeeding.Id);
        delivered.ProcessedOnUtc.ShouldNotBeNull();
        delivered.FailedOnUtc.ShouldBeNull();
    }

    [Fact]
    public async Task RetentionDeleteRemovesAtMostBatchSizeRowsPerCall()
    {
        // Arrange
        var terminalTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var processedRows = Enumerable.Range(0, 3).Select(offset =>
        {
            var message = NewMessage(terminalTime.AddSeconds(offset));
            message.ProcessedOnUtc = terminalTime.AddSeconds(offset);
            return message;
        }).ToList();
        var pending = NewMessage(terminalTime);
        await SeedAsync([.. processedRows, pending]);
        await using var relayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());
        var cutoff = terminalTime.AddDays(1);

        // Act
        var firstSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);
        var secondSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);
        var thirdSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);

        // Assert
        firstSweep.ShouldBe(2);
        secondSweep.ShouldBe(1);
        thirdSweep.ShouldBe(0);
        var remaining = await QueryMessagesAsync();
        remaining.ShouldHaveSingleItem().Id.ShouldBe(pending.Id);
    }

    [Fact]
    public async Task RetentionDeleteKeepsADeadLetteredRowUntilItIsOlderThanTheDeadLetteredCutoff()
    {
        // Arrange
        var terminalTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var processed = NewMessage(terminalTime);
        processed.ProcessedOnUtc = terminalTime;
        var deadLettered = NewMessage(terminalTime);
        deadLettered.FailedOnUtc = terminalTime;
        var pending = NewMessage(terminalTime);
        await SeedAsync([processed, deadLettered, pending]);
        await using var relayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());
        var afterTerminal = terminalTime.AddDays(1);

        // Act
        var firstSweep = await store.DeleteProcessedAsync(afterTerminal, terminalTime.AddDays(-1), 10, CancellationToken);
        var afterFirstSweep = await QueryMessagesAsync();
        var secondSweep = await store.DeleteProcessedAsync(afterTerminal, afterTerminal, 10, CancellationToken);

        // Assert
        firstSweep.ShouldBe(1);
        afterFirstSweep.Select(row => row.Id).ShouldBe([deadLettered.Id, pending.Id], ignoreOrder: true);
        secondSweep.ShouldBe(1);
        var remaining = await QueryMessagesAsync();
        remaining.ShouldHaveSingleItem().Id.ShouldBe(pending.Id);
    }

    [Fact]
    public async Task RetentionDeleteKeepsADeadLetteredRowThatBecomesPendingBeforeTheDelete()
    {
        // Arrange
        var failedOnUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var replayed = NewDeadLetter(failedOnUtc, failedOnUtc);
        var deadLettered = NewDeadLetter(failedOnUtc.AddSeconds(1), failedOnUtc);
        await SeedAsync([replayed, deadLettered]);
        await using var context = NewContext(new BeforeFirstSaveInterceptor(async () =>
        {
            await using var other = NewContext();
            await NewStore(other).ResetDeadLetteredAsync([replayed.Id], CancellationToken);
        }));
        var store = NewStore(context);
        var cutoff = failedOnUtc.AddDays(1);

        // Act
        var deleted = await store.DeleteProcessedAsync(cutoff, cutoff, 10, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        var remaining = await QuerySingleMessageAsync();
        remaining.Id.ShouldBe(replayed.Id);
        remaining.FailedOnUtc.ShouldBeNull();
    }

    [Fact]
    public async Task RetentionDeleteSkipsARowThatAnotherSweepDeleted()
    {
        // Arrange
        var failedOnUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var cutoff = failedOnUtc.AddDays(1);
        await SeedAsync([NewDeadLetter(failedOnUtc, failedOnUtc), NewDeadLetter(failedOnUtc.AddSeconds(1), failedOnUtc)]);
        await using var context = NewContext(new BeforeFirstSaveInterceptor(async () =>
        {
            await using var other = NewContext();
            await NewStore(other).DeleteProcessedAsync(cutoff, cutoff, 1, CancellationToken);
        }));
        var store = NewStore(context);

        // Act
        var deleted = await store.DeleteProcessedAsync(cutoff, cutoff, 10, CancellationToken);

        // Assert
        deleted.ShouldBe(1);
        (await QueryMessagesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task RelayRecordsARowThatAnotherRelayRecordedAtTheSameTime()
    {
        // Arrange
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await SeedAsync([NewMessage(baseTime), NewMessage(baseTime.AddSeconds(1))]);
        var dispatched = new List<OutboxMessageData>();
        await using var context = NewContext(new BeforeFirstSaveInterceptor(async () =>
        {
            await using var other = NewContext();
            await NewStore(other).RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);
        }));
        var store = NewStore(context);

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        processed.ShouldBe(2);
        dispatched.Count.ShouldBe(4);
        (await QueryMessagesAsync()).ShouldAllBe(row => row.ProcessedOnUtc != null);
    }

    [Fact]
    public async Task ResetDeadLetteredMakesDeadLetteredRowsPendingInBatchesAndById()
    {
        // Arrange
        var failedOnUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var deadLettered = Enumerable.Range(0, 4).Select(offset => NewDeadLetter(failedOnUtc.AddSeconds(offset), failedOnUtc)).ToList();
        var processed = NewMessage(failedOnUtc);
        processed.ProcessedOnUtc = failedOnUtc;
        await SeedAsync([.. deadLettered, processed]);
        await using var replayScope = Factory.Services.CreateAsyncScope();
        var store = NewStore(replayScope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>());

        // Act
        var resetById = await store.ResetDeadLetteredAsync([deadLettered[3].Id, processed.Id, Guid.NewGuid()], CancellationToken);
        var beforeTheFailures = await store.ResetDeadLetteredAsync(failedOnUtc.AddSeconds(-1), 2, CancellationToken);
        var firstBatch = await store.ResetDeadLetteredAsync(failedOnUtc, 2, CancellationToken);
        var secondBatch = await store.ResetDeadLetteredAsync(failedOnUtc, 2, CancellationToken);
        var thirdBatch = await store.ResetDeadLetteredAsync(failedOnUtc, 2, CancellationToken);

        // Assert
        resetById.ShouldBe(1);
        beforeTheFailures.ShouldBe(0);
        new[] { firstBatch, secondBatch, thirdBatch }.ShouldBe([2, 1, 0]);
        var rows = await QueryMessagesAsync();
        rows.Count(row => row.ProcessedOnUtc == null && row.FailedOnUtc == null && row.RetryCount == 0).ShouldBe(4);
        rows.Single(row => row.Id == processed.Id).ProcessedOnUtc.ShouldNotBeNull();
    }

    private async Task SeedAsync(IEnumerable<OutboxMessage> messages)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>();
        foreach (var message in messages)
        {
            capture.OutboxMessages.Add(message);
        }

        await capture.SaveChangesAsync(CancellationToken);
    }

    private async Task<OutboxMessage> QuerySingleMessageAsync()
    {
        var messages = await QueryMessagesAsync();
        return messages.ShouldHaveSingleItem();
    }

    private async Task<List<OutboxMessage>> QueryMessagesAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CosmosProbeDbContext>();
        return await context.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
    }

    private CosmosProbeDbContext NewContext(params IInterceptor[] interceptors)
    {
        var options = ScopedServices.GetRequiredService<DbContextOptions<CosmosProbeDbContext>>();
        return new(new DbContextOptionsBuilder<CosmosProbeDbContext>(options).AddInterceptors(interceptors).Options);
    }

    private static CosmosOutboxStore<CosmosProbeDbContext> NewStore(CosmosProbeDbContext context) =>
        new(context, TimeProvider.System);

    private static OutboxMessage NewMessage(DateTimeOffset occurredOnUtc) => new()
    {
        Type = "TestMessage",
        Content = "{}",
        OccurredOnUtc = occurredOnUtc,
        Destination = OutboxDestination.DomainEvent,
    };

    private static OutboxMessage NewDeadLetter(DateTimeOffset occurredOnUtc, DateTimeOffset failedOnUtc)
    {
        var message = NewMessage(occurredOnUtc);
        message.FailedOnUtc = failedOnUtc;
        message.RetryCount = 5;
        return message;
    }

    private static Func<OutboxMessageData, CancellationToken, Task<string?>> RecordingDispatch(List<OutboxMessageData> dispatched) =>
        (message, _) =>
        {
            dispatched.Add(message);
            return Task.FromResult<string?>(null);
        };

    private static Func<OutboxMessageData, CancellationToken, Task<string?>> FailingDispatch(string error) =>
        (_, _) => Task.FromResult<string?>(error);

    private sealed class BeforeFirstSaveInterceptor(Func<Task> beforeSave) : SaveChangesInterceptor
    {
        private bool _hasRun;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_hasRun && eventData.Context!.ChangeTracker.HasChanges())
            {
                _hasRun = true;
                await beforeSave();
            }

            return result;
        }
    }
}
