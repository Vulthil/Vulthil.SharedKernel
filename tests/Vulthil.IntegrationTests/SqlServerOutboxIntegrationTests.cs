using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Events;
using Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Exercises the SQL Server outbox path end to end against a real SQL Server: domain-event capture on
/// <c>SaveChangesAsync</c>, the row-locking relay fetch with <c>READ_COMMITTED_SNAPSHOT</c> on and off, success and
/// failure recording, dead-lettering at the retry limit, handler errors that end only their statement or the whole
/// transaction, the retrying execution strategy, the retention-sweep batch contract and its separate cutoff for
/// dead-lettered rows, a replay next to a running relay, and a domain event whose type name is longer than 256 characters.
/// </summary>
public sealed class SqlServerOutboxIntegrationTests(SqlServerOutboxHostFixture fixture) : BaseUnitTestCase, IClassFixture<SqlServerOutboxHostFixture>
{
    protected override async ValueTask DisposeAsyncCore()
    {
        await fixture.ResetOutboxStateAsync(CancellationToken);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task UseSqlServerAppliesTheSettingsAndTheDbContextOptionsAndTurnsOnRetries()
    {
        // Arrange
        await using var scope = fixture.Services.CreateAsyncScope();

        // Act
        var context = scope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();

        // Assert
        context.Database.GetCommandTimeout().ShouldBe(SqlServerOutboxHostFixture.CommandTimeoutSeconds);
        context.Database.CreateExecutionStrategy().RetriesOnFailure.ShouldBeTrue();
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>().ShouldNotBeNull()
            .Interceptors.ShouldNotBeNull()
            .ShouldContain(interceptor => interceptor is SqlServerOutboxHostFixture.MarkerCommandInterceptor);
    }

    [Fact]
    public async Task ResolvesTheSqlServerStoreAndRelaysACapturedDomainEvent()
    {
        // Arrange
        var probeId = await CaptureAsync(OutboxProbe.Create());
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = relayScope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        store.ShouldBeOfType<SqlServerOutboxStore<SqlServerOutboxDbContext>>();
        processed.ShouldBe(1);
        var message = dispatched.ShouldHaveSingleItem();
        message.Type.ShouldBe(typeof(OutboxProbeCreated).FullName);
        message.Content.ShouldContain(probeId.ToString());
        message.Destination.ShouldBe(OutboxDestination.DomainEvent);
        var row = await QuerySingleMessageAsync();
        row.ProcessedOnUtc.ShouldNotBeNull();
        row.FailedOnUtc.ShouldBeNull();
    }

    [Fact]
    public async Task RelayDispatchesMessagesInOccurredOnOrder()
    {
        // Arrange
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var seeded = Enumerable.Range(0, 6).Select(offset => NewMessage(baseTime.AddSeconds(5 - offset))).ToList();
        await SeedAsync(seeded);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        processed.ShouldBe(6);
        dispatched.Select(message => message.Id).ShouldBe(Enumerable.Reverse(seeded).Select(message => message.Id));
    }

    [Fact]
    public async Task MessagesWithTheSameTimestampAreDispatchedInTheOrderSqlServerSortsTheirIds()
    {
        // Arrange
        var occurredOnUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var seeded = Enumerable.Range(0, 6).Select(_ => NewMessage(occurredOnUtc)).ToList();
        await SeedAsync(seeded);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var dispatched = new List<OutboxMessageData>();

        // Act
        await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken, batchSize: 3);
        await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken, batchSize: 3);

        // Assert
        dispatched.Select(message => message.Id).ShouldBe(seeded.Select(message => message.Id).OrderBy(id => new SqlGuid(id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentStoresClaimAndRecordDisjointBatches(bool readCommittedSnapshot)
    {
        // Arrange
        await SetReadCommittedSnapshotAsync(readCommittedSnapshot);
        var baseTime = DateTimeOffset.UtcNow;
        var seeded = Enumerable.Range(0, 4).Select(offset => NewMessage(baseTime.AddSeconds(offset))).ToList();
        await SeedAsync(seeded);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var scopeA = fixture.Services.CreateAsyncScope();
        await using var scopeB = fixture.Services.CreateAsyncScope();
        var storeA = NewStore(scopeA.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var storeB = NewStore(scopeB.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var dispatchedA = new List<Guid>();
        var dispatchedB = new List<Guid>();
        var firstDispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var batchA = storeA.RelayBatchAsync(async (message, cancellationToken) =>
        {
            dispatchedA.Add(message.Id);
            firstDispatchStarted.TrySetResult();
            await releaseFirstBatch.Task.WaitAsync(cancellationToken);
            return null;
        }, timeout.Token, batchSize: 2);
        await firstDispatchStarted.Task.WaitAsync(timeout.Token);
        var processedB = await storeB.RelayBatchAsync((message, _) =>
        {
            dispatchedB.Add(message.Id);
            return Task.FromResult<string?>(null);
        }, timeout.Token, batchSize: 2);
        releaseFirstBatch.SetResult();
        var processedA = await batchA;

        // Assert
        processedA.ShouldBe(2);
        processedB.ShouldBe(2);
        dispatchedA.ShouldBe(seeded.Take(2).Select(message => message.Id));
        dispatchedB.ShouldBe(seeded.Skip(2).Select(message => message.Id));
        (await QueryMessagesAsync()).ShouldAllBe(row => row.ProcessedOnUtc != null);
    }

    [Fact]
    public async Task ATransientErrorRunsTheWholeRelayUnitAgain()
    {
        // Arrange
        await SeedAsync([NewMessage(DateTimeOffset.UtcNow)]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = new FailsOnceStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        processed.ShouldBe(1);
        dispatched.Count.ShouldBe(2);
        var row = await QuerySingleMessageAsync();
        row.ProcessedOnUtc.ShouldNotBeNull();
        row.RetryCount.ShouldBe(0);
    }

    [Fact]
    public async Task AFailedStatementInOneDispatchStillLetsTheBatchBeRecorded()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var failing = NewMessage(baseTime);
        var succeeding = NewMessage(baseTime.AddSeconds(1));
        await SeedAsync([failing, succeeding]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var context = relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        var store = NewStore(context);

        // Act
        var processed = await store.RelayBatchAsync(async (message, cancellationToken) =>
        {
            context.Probes.Add(new OutboxProbe(message.Id));
            await context.SaveChangesAsync(cancellationToken);
            if (message.Id == failing.Id)
            {
                await context.Database.ExecuteSqlRawAsync("SELECT 1 / 0", cancellationToken);
            }

            return null;
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        var rows = await QueryMessagesAsync();
        var failed = rows.Single(row => row.Id == failing.Id);
        failed.RetryCount.ShouldBe(1);
        failed.Error.ShouldNotBeNull().ShouldContain("Divide by zero");
        rows.Single(row => row.Id == succeeding.Id).ProcessedOnUtc.ShouldNotBeNull();
        (await QueryProbeIdsAsync()).ShouldBe([succeeding.Id]);
    }

    [Theory]
    [InlineData("DECLARE @number int = CAST('not a number' AS int)", "Conversion failed")]
    [InlineData("SET XACT_ABORT ON; SELECT 1 / 0", "Divide by zero")]
    public async Task AnErrorThatEndsTheTransactionCountsOnlyAgainstItsOwnMessage(string failingStatement, string expectedError)
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var before = NewMessage(baseTime);
        var failing = NewMessage(baseTime.AddSeconds(1));
        var after = NewMessage(baseTime.AddSeconds(2));
        await SeedAsync([before, failing, after]);

        // Act
        var processedWithTheError = await RelayAsync();
        var rowsAfterTheError = await QueryMessagesAsync();
        var probesAfterTheError = await QueryProbeIdsAsync();
        var processed = await RelayAsync();

        // Assert
        processedWithTheError.ShouldBe(0);
        rowsAfterTheError.ShouldAllBe(row => row.ProcessedOnUtc == null);
        rowsAfterTheError.Where(row => row.Id != failing.Id).ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
        var failed = rowsAfterTheError.Single(row => row.Id == failing.Id);
        failed.RetryCount.ShouldBe(1);
        failed.FailedOnUtc.ShouldNotBeNull();
        failed.Error.ShouldNotBeNull().ShouldContain(expectedError);
        probesAfterTheError.ShouldBeEmpty();
        processed.ShouldBe(2);
        (await QueryProbeIdsAsync()).ShouldBe([before.Id, after.Id], ignoreOrder: true);

        async Task<int> RelayAsync()
        {
            await using var relayScope = fixture.Services.CreateAsyncScope();
            var context = relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
            return await NewStore(context).RelayBatchAsync(async (message, cancellationToken) =>
            {
                if (message.Id == failing.Id)
                {
                    await context.Database.ExecuteSqlRawAsync(failingStatement, cancellationToken);
                }

                context.Probes.Add(new OutboxProbe(message.Id));
                return null;
            }, CancellationToken, maxRetries: 1);
        }
    }

    [Fact]
    public async Task AnErrorThatEndsTheTransactionCountsAgainstItsMessageWhenTheHandlerCatchesIt()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var before = NewMessage(baseTime);
        var failing = NewMessage(baseTime.AddSeconds(1));
        await SeedAsync([before, failing]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var context = relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();

        // Act
        var processed = await NewStore(context).RelayBatchAsync(async (message, cancellationToken) =>
        {
            if (message.Id == before.Id)
            {
                context.Probes.Add(new OutboxProbe(message.Id));
                return null;
            }

            await Should.ThrowAsync<SqlException>(() =>
                context.Database.ExecuteSqlRawAsync("DECLARE @number int = CAST('not a number' AS int)", cancellationToken));
            return null;
        }, CancellationToken);

        // Assert
        processed.ShouldBe(0);
        var rows = await QueryMessagesAsync();
        rows.ShouldAllBe(row => row.ProcessedOnUtc == null);
        rows.Single(row => row.Id == before.Id).RetryCount.ShouldBe(0);
        rows.Single(row => row.Id == failing.Id).RetryCount.ShouldBe(1);
        (await QueryProbeIdsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task FailuresIncrementRetryCountAndDeadLetterAtMaxRetries()
    {
        // Arrange
        var message = NewMessage(DateTimeOffset.UtcNow);
        await SeedAsync([message]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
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
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplayDoesNotWaitForTheRowsThatARunningRelayClaimed(bool readCommittedSnapshot)
    {
        // Arrange
        await SetReadCommittedSnapshotAsync(readCommittedSnapshot);
        var now = DateTimeOffset.UtcNow;
        var pending = Enumerable.Range(0, 2).Select(offset => NewMessage(now.AddSeconds(offset)));
        var deadLettered = Enumerable.Range(0, 3).Select(offset => NewDeadLetter(now.AddMinutes(-offset))).ToList();
        await SeedAsync([.. pending, .. deadLettered]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await using var relayScope = fixture.Services.CreateAsyncScope();
        await using var replayScope = fixture.Services.CreateAsyncScope();
        var relayStore = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var replayStore = NewStore(replayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var dispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = relayStore.RelayBatchAsync(async (_, cancellationToken) =>
        {
            dispatchStarted.TrySetResult();
            await releaseDispatch.Task.WaitAsync(cancellationToken);
            return null;
        }, CancellationToken);
        await dispatchStarted.Task.WaitAsync(timeout.Token);

        // Act
        int reset;
        try
        {
            reset = await replayStore.ResetDeadLetteredAsync(now, batchSize: 10, timeout.Token);
        }
        finally
        {
            releaseDispatch.SetResult();
            await relay;
        }

        // Assert
        reset.ShouldBe(deadLettered.Count);
        (await QueryMessagesAsync()).ShouldAllBe(row => row.FailedOnUtc == null);
    }

    [Fact]
    public async Task RetentionDeleteRemovesAtMostBatchSizeRowsPerCall()
    {
        // Arrange
        var terminalTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var processedRows = Enumerable.Range(0, 5).Select(offset =>
        {
            var message = NewMessage(terminalTime.AddSeconds(offset));
            message.ProcessedOnUtc = terminalTime.AddSeconds(offset);
            return message;
        }).ToList();
        var pending = NewMessage(terminalTime);
        await SeedAsync([.. processedRows, pending]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
        var cutoff = terminalTime.AddDays(1);

        // Act
        var firstSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);
        var secondSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);
        var thirdSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);
        var fourthSweep = await store.DeleteProcessedAsync(cutoff, cutoff, 2, CancellationToken);

        // Assert
        firstSweep.ShouldBe(2);
        secondSweep.ShouldBe(2);
        thirdSweep.ShouldBe(1);
        fourthSweep.ShouldBe(0);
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
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>());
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
    public async Task ADomainEventWhoseTypeNameIsLongerThan256CharactersIsCapturedAndRelayed()
    {
        // Arrange
        var eventType = typeof(ProbeStatusChanged<Pending, Settled>);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = relayScope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var dispatched = new List<OutboxMessageData>();

        // Act
        await CaptureAsync(OutboxProbe.Create(static probeId =>
            new ProbeStatusChanged<Pending, Settled>(probeId, new Pending("Awaiting payment"), new Settled("PAY-1"))));
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        eventType.FullName.ShouldNotBeNull().Length.ShouldBeGreaterThan(256);
        processed.ShouldBe(1);
        var message = dispatched.ShouldHaveSingleItem();
        message.Type.ShouldBe(eventType.FullName);
        OutboxMessageTypes.Resolve(message.Type).ShouldBe(eventType);
        var row = await QuerySingleMessageAsync();
        row.ProcessedOnUtc.ShouldNotBeNull();
    }

    private async Task SetReadCommittedSnapshotAsync(bool enabled)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        SqlConnection.ClearPool((SqlConnection)context.Database.GetDbConnection());
        await context.Database.ExecuteSqlRawAsync(
            enabled
                ? "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE"
                : "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE",
            CancellationToken);
        var isOn = await context.Database
            .SqlQuery<bool>($"SELECT is_read_committed_snapshot_on AS Value FROM sys.databases WHERE database_id = DB_ID()")
            .SingleAsync(CancellationToken);
        isOn.ShouldBe(enabled);
    }

    private async Task<List<Guid>> QueryProbeIdsAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        return await context.Probes.AsNoTracking().Select(probe => probe.Id).ToListAsync(CancellationToken);
    }

    private async Task<Guid> CaptureAsync(OutboxProbe probe)
    {
        await using var captureScope = fixture.Services.CreateAsyncScope();
        var context = captureScope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        context.Probes.Add(probe);
        await context.SaveChangesAsync(CancellationToken);
        return probe.Id;
    }

    private async Task SeedAsync(IEnumerable<OutboxMessage> messages)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        context.OutboxMessages.AddRange(messages);
        await context.SaveChangesAsync(CancellationToken);
    }

    private async Task<OutboxMessage> QuerySingleMessageAsync()
    {
        var messages = await QueryMessagesAsync();
        return messages.ShouldHaveSingleItem();
    }

    private async Task<List<OutboxMessage>> QueryMessagesAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<SqlServerOutboxDbContext>();
        return await context.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
    }

    private static SqlServerOutboxStore<SqlServerOutboxDbContext> NewStore(SqlServerOutboxDbContext context) =>
        new(context, TimeProvider.System);

    private static OutboxMessage NewMessage(DateTimeOffset occurredOnUtc) => new()
    {
        Type = "TestMessage",
        Content = "{}",
        OccurredOnUtc = occurredOnUtc,
        Destination = OutboxDestination.DomainEvent,
    };

    private static OutboxMessage NewDeadLetter(DateTimeOffset failedOnUtc)
    {
        var message = NewMessage(failedOnUtc);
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

    /// <summary>
    /// A store whose first attempt to record a batch fails with an error that EF Core treats as transient.
    /// </summary>
    private sealed class FailsOnceStore(SqlServerOutboxDbContext context) : SqlServerOutboxStore<SqlServerOutboxDbContext>(context, TimeProvider.System)
    {
        private bool _hasFailed;

        protected override Task<IReadOnlyList<Guid>> UpdateMessagesAsync(IReadOnlyList<Guid> successIds, IReadOnlyList<OutboxMessageFailure> failures, int maxRetries, DateTimeOffset processedOnUtc, CancellationToken cancellationToken)
        {
            if (_hasFailed)
            {
                return base.UpdateMessagesAsync(successIds, failures, maxRetries, processedOnUtc, cancellationToken);
            }

            _hasFailed = true;
            throw new TimeoutException("The first attempt fails.");
        }
    }

    public sealed record ProbeStatusChanged<TFrom, TTo>(Guid ProbeId, TFrom From, TTo To) : IDomainEvent;

    public sealed record Pending(string Reason);

    public sealed record Settled(string Reference);
}
