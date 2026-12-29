using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Events;
using Vulthil.SharedKernel.Infrastructure.MySql.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Exercises the MySQL outbox path end to end against a real MySQL server: domain-event capture on
/// <c>SaveChangesAsync</c>, the <c>FOR UPDATE SKIP LOCKED</c> relay fetch, set-based success and failure recording,
/// dead-lettering at the retry limit, a deadlock or a lost connection that ends the relay transaction, a lock wait
/// timeout that ends only its statement, the retention-sweep batch contract and its separate cutoff for dead-lettered
/// rows, and a domain event whose type name is longer than 256 characters.
/// </summary>
public sealed class MySqlOutboxIntegrationTests(MySqlOutboxHostFixture fixture) : BaseUnitTestCase, IClassFixture<MySqlOutboxHostFixture>
{
    protected override async ValueTask DisposeAsyncCore()
    {
        await fixture.ResetOutboxStateAsync(CancellationToken);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task UseMySqlAppliesTheMySqlOptionsAndTheDbContextOptions()
    {
        // Arrange
        await using var scope = fixture.Services.CreateAsyncScope();

        // Act
        var context = scope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();

        // Assert
        context.Database.GetCommandTimeout().ShouldBe(MySqlOutboxHostFixture.CommandTimeoutSeconds);
        context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>().ShouldNotBeNull()
            .Interceptors.ShouldNotBeNull()
            .ShouldContain(interceptor => interceptor is MySqlOutboxHostFixture.MarkerCommandInterceptor);
    }

    [Fact]
    public async Task ResolvesTheMySqlStoreAndRelaysACapturedDomainEvent()
    {
        // Arrange
        var probeId = await CaptureAsync(OutboxProbe.Create());
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = relayScope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        store.ShouldBeOfType<MySqlOutboxStore<MySqlOutboxDbContext>>();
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
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>());
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync(RecordingDispatch(dispatched), CancellationToken);

        // Assert
        processed.ShouldBe(6);
        dispatched.Select(message => message.Id).ShouldBe(Enumerable.Reverse(seeded).Select(message => message.Id));
    }

    [Fact]
    public async Task FailuresIncrementRetryCountAndDeadLetterAtMaxRetries()
    {
        // Arrange
        var message = NewMessage(DateTimeOffset.UtcNow);
        await SeedAsync([message]);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>());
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
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>());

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeadlockInOneDispatchLosesAndRepeatsNoWriteAndCountsOnlyAgainstItsOwnMessage(bool handlerCatchesTheError)
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var before = NewMessage(baseTime);
        var deadlocked = NewMessage(baseTime.AddSeconds(1));
        var after = NewMessage(baseTime.AddSeconds(2));
        await SeedAsync([before, deadlocked, after]);
        var lockedRows = await SeedProbesAsync(2);
        var hasDeadlocked = false;

        // Act
        var relayedWithTheDeadlock = await RelayAsync();
        var rowsAfterTheDeadlock = await QueryMessagesAsync();
        var probesAfterTheDeadlock = await QueryProbeIdsAsync();
        var relayedAfterTheDeadlock = await RelayAsync();

        // Assert
        relayedWithTheDeadlock.ShouldBe(0);
        rowsAfterTheDeadlock.ShouldAllBe(row => row.ProcessedOnUtc == null && row.FailedOnUtc == null);
        rowsAfterTheDeadlock.Where(row => row.Id != deadlocked.Id).ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
        var failed = rowsAfterTheDeadlock.Single(row => row.Id == deadlocked.Id);
        failed.RetryCount.ShouldBe(1);
        failed.Error.ShouldNotBeNull().ShouldContain(handlerCatchesTheError ? "SAVEPOINT" : "Deadlock found");
        probesAfterTheDeadlock.ShouldBe(lockedRows, ignoreOrder: true);
        relayedAfterTheDeadlock.ShouldBe(3);
        var rows = await QueryMessagesAsync();
        rows.ShouldAllBe(row => row.ProcessedOnUtc != null && row.FailedOnUtc == null);
        rows.Sum(row => row.RetryCount).ShouldBe(1);
        (await QueryProbeIdsAsync()).ShouldBe([.. lockedRows, before.Id, deadlocked.Id, after.Id], ignoreOrder: true);

        async Task<int> RelayAsync()
        {
            await using var relayScope = fixture.Services.CreateAsyncScope();
            var context = relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
            return await NewStore(context).RelayBatchAsync(async (message, cancellationToken) =>
            {
                if (message.Id == deadlocked.Id && !hasDeadlocked)
                {
                    hasDeadlocked = true;
                    var error = await Should.ThrowAsync<MySqlException>(() => LoseADeadlockAsync(context, lockedRows, cancellationToken));
                    error.ErrorCode.ShouldBe(MySqlErrorCode.LockDeadlock);
                    return handlerCatchesTheError ? null : error.Message;
                }

                context.Probes.Add(new OutboxProbe(message.Id));
                await context.SaveChangesAsync(cancellationToken);
                return null;
            }, CancellationToken);
        }
    }

    [Fact]
    public async Task ALostConnectionInOneDispatchLosesAndRepeatsNoWriteAndCountsOnlyAgainstItsOwnMessage()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var before = NewMessage(baseTime);
        var disconnected = NewMessage(baseTime.AddSeconds(1));
        var after = NewMessage(baseTime.AddSeconds(2));
        await SeedAsync([before, disconnected, after]);
        var hasDisconnected = false;

        // Act
        var relayedWithTheLostConnection = await RelayAsync();
        var rowsAfterTheLostConnection = await QueryMessagesAsync();
        var probesAfterTheLostConnection = await QueryProbeIdsAsync();
        var relayedAfterTheLostConnection = await RelayAsync();

        // Assert
        relayedWithTheLostConnection.ShouldBe(0);
        rowsAfterTheLostConnection.ShouldAllBe(row => row.ProcessedOnUtc == null && row.FailedOnUtc == null);
        rowsAfterTheLostConnection.Where(row => row.Id != disconnected.Id).ShouldAllBe(row => row.RetryCount == 0 && row.Error == null);
        rowsAfterTheLostConnection.Single(row => row.Id == disconnected.Id).RetryCount.ShouldBe(1);
        probesAfterTheLostConnection.ShouldBeEmpty();
        relayedAfterTheLostConnection.ShouldBe(3);
        (await QueryProbeIdsAsync()).ShouldBe([before.Id, disconnected.Id, after.Id], ignoreOrder: true);

        async Task<int> RelayAsync()
        {
            await using var relayScope = fixture.Services.CreateAsyncScope();
            var context = relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
            return await NewStore(context).RelayBatchAsync(async (message, cancellationToken) =>
            {
                if (message.Id == disconnected.Id && !hasDisconnected)
                {
                    hasDisconnected = true;
                    await context.Database.ExecuteSqlRawAsync("KILL CONNECTION_ID()", cancellationToken);
                }

                context.Probes.Add(new OutboxProbe(message.Id));
                return null;
            }, CancellationToken);
        }
    }

    [Fact]
    public async Task ALockWaitTimeoutInOneDispatchStillLetsTheBatchBeRecorded()
    {
        // Arrange
        var baseTime = DateTimeOffset.UtcNow;
        var before = NewMessage(baseTime);
        var timedOut = NewMessage(baseTime.AddSeconds(1));
        var after = NewMessage(baseTime.AddSeconds(2));
        await SeedAsync([before, timedOut, after]);
        var lockedRow = (await SeedProbesAsync(1)).Single();
        await using var rivalScope = fixture.Services.CreateAsyncScope();
        var rival = rivalScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        await using var rivalTransaction = await rival.Database.BeginTransactionAsync(CancellationToken);
        await LockProbeAsync(rival, lockedRow, CancellationToken);
        await using var relayScope = fixture.Services.CreateAsyncScope();
        var context = relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        var store = NewStore(context);

        // Act
        var relayed = await store.RelayBatchAsync(async (message, cancellationToken) =>
        {
            context.Probes.Add(new OutboxProbe(message.Id));
            await context.SaveChangesAsync(cancellationToken);
            if (message.Id == timedOut.Id)
            {
                await context.Database.ExecuteSqlRawAsync("SET SESSION innodb_lock_wait_timeout = 1", cancellationToken);
                await LockProbeAsync(context, lockedRow, cancellationToken);
            }

            return null;
        }, CancellationToken);

        // Assert
        relayed.ShouldBe(2);
        var rows = await QueryMessagesAsync();
        var failed = rows.Single(row => row.Id == timedOut.Id);
        failed.ProcessedOnUtc.ShouldBeNull();
        failed.RetryCount.ShouldBe(1);
        failed.Error.ShouldNotBeNull().ShouldContain("Lock wait timeout exceeded");
        rows.Where(row => row.Id != timedOut.Id).ShouldAllBe(row => row.ProcessedOnUtc != null && row.RetryCount == 0);
        (await QueryProbeIdsAsync()).ShouldBe([lockedRow, before.Id, after.Id], ignoreOrder: true);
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
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>());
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
        var store = NewStore(relayScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>());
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

    /// <summary>
    /// Makes a real deadlock between the relay's transaction and a rival one, and lets the relay lose it: InnoDB rolls
    /// back the transaction that changed fewer rows, and the rival inserts many.
    /// </summary>
    private async Task LoseADeadlockAsync(MySqlOutboxDbContext relay, List<Guid> lockedRows, CancellationToken cancellationToken)
    {
        await using var rivalScope = fixture.Services.CreateAsyncScope();
        var rival = rivalScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        await using var rivalTransaction = await rival.Database.BeginTransactionAsync(cancellationToken);
        rival.Probes.AddRange(Enumerable.Range(0, 200).Select(_ => new OutboxProbe(Guid.CreateVersion7())));
        await rival.SaveChangesAsync(cancellationToken);
        await LockProbeAsync(rival, lockedRows[0], cancellationToken);
        await LockProbeAsync(relay, lockedRows[1], cancellationToken);

        await Task.WhenAll(
            LockProbeAsync(rival, lockedRows[1], cancellationToken),
            LockProbeAsync(relay, lockedRows[0], cancellationToken));
    }

    private static Task<int> LockProbeAsync(MySqlOutboxDbContext context, Guid probeId, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync($"SELECT Id FROM Probes WHERE Id = {probeId} FOR UPDATE", cancellationToken);

    private async Task<List<Guid>> SeedProbesAsync(int count)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        var probes = Enumerable.Range(0, count).Select(_ => new OutboxProbe(Guid.CreateVersion7())).ToList();
        context.Probes.AddRange(probes);
        await context.SaveChangesAsync(CancellationToken);
        return probes.ConvertAll(probe => probe.Id);
    }

    private async Task<List<Guid>> QueryProbeIdsAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        return await context.Probes.AsNoTracking().Select(probe => probe.Id).ToListAsync(CancellationToken);
    }

    private async Task<Guid> CaptureAsync(OutboxProbe probe)
    {
        await using var captureScope = fixture.Services.CreateAsyncScope();
        var context = captureScope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        context.Probes.Add(probe);
        await context.SaveChangesAsync(CancellationToken);
        return probe.Id;
    }

    private async Task SeedAsync(IEnumerable<OutboxMessage> messages)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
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
        var context = scope.ServiceProvider.GetRequiredService<MySqlOutboxDbContext>();
        return await context.OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
    }

    private static MySqlOutboxStore<MySqlOutboxDbContext> NewStore(MySqlOutboxDbContext context) =>
        new(context, TimeProvider.System);

    private static OutboxMessage NewMessage(DateTimeOffset occurredOnUtc) => new()
    {
        Type = "TestMessage",
        Content = "{}",
        OccurredOnUtc = occurredOnUtc,
        Destination = OutboxDestination.DomainEvent,
    };

    private static Func<OutboxMessageData, CancellationToken, Task<string?>> RecordingDispatch(List<OutboxMessageData> dispatched) =>
        (message, _) =>
        {
            dispatched.Add(message);
            return Task.FromResult<string?>(null);
        };

    private static Func<OutboxMessageData, CancellationToken, Task<string?>> FailingDispatch(string error) =>
        (_, _) => Task.FromResult<string?>(error);

    public sealed record ProbeStatusChanged<TFrom, TTo>(Guid ProbeId, TFrom From, TTo To) : IDomainEvent;

    public sealed record Pending(string Reason);

    public sealed record Settled(string Reference);
}
