using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Replays dead-lettered outbox rows on a real provider database, through the real <c>Use*</c> plus
/// <c>EnableOutboxProcessing</c> registration: the rows become pending with a full retry budget, the relay wakes once, and
/// the next relay batch sends them with the same ids.
/// </summary>
/// <typeparam name="TFixture">The provider host fixture.</typeparam>
/// <typeparam name="TDbContext">The provider-mapped context.</typeparam>
public abstract class OutboxDeadLetterReplayIntegrationTests<TFixture, TDbContext>(TFixture fixture) : BaseUnitTestCase
    where TFixture : ProviderOutboxHostFixture<TDbContext>
    where TDbContext : DbContext, ISaveOutboxMessages
{
    private readonly DateTimeOffset _baseTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private IOutboxDeadLetterReplayer Replayer => fixture.Services.GetRequiredService<IOutboxDeadLetterReplayer>();

    protected override async ValueTask DisposeAsyncCore()
    {
        await fixture.ResetOutboxStateAsync(CancellationToken);
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task ADeadLetteredRowIsRelayedAgainAfterAReplayWithTheSameIdAndAFullRetryBudget()
    {
        // Arrange
        var message = NewMessage(_baseTime);
        await SeedAsync([message]);
        await RelayAsync((_, _) => Task.FromResult<string?>("broker unavailable"), maxRetries: 1);
        var deadLettered = await QueryAsync();

        // Act
        var replayed = await Replayer.ReplayAllAsync(CancellationToken);
        await RelayAsync((_, _) => Task.FromResult<string?>("broker unavailable"), maxRetries: 2);
        var failedOnceMore = await QueryAsync();
        var dispatched = new List<Guid>();
        await RelayAsync((row, _) =>
        {
            dispatched.Add(row.Id);
            return Task.FromResult<string?>(null);
        }, maxRetries: 2);

        // Assert
        deadLettered.ShouldHaveSingleItem().FailedOnUtc.ShouldNotBeNull();
        replayed.ShouldBe(1);
        fixture.Signal.NotifyCount.ShouldBe(1);
        var pending = failedOnceMore.ShouldHaveSingleItem();
        pending.FailedOnUtc.ShouldBeNull();
        pending.RetryCount.ShouldBe(1);
        dispatched.ShouldBe([message.Id]);
        (await QueryAsync()).ShouldHaveSingleItem().ProcessedOnUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task ReplayAllResetsMoreRowsThanOneBatchHoldsAndLeavesTheOtherRowsAsTheyWere()
    {
        // Arrange
        const int DeadLetters = 1_100;
        var processed = NewMessage(_baseTime);
        processed.ProcessedOnUtc = _baseTime;
        var retried = NewMessage(_baseTime);
        retried.RetryCount = 2;
        await SeedAsync([.. Enumerable.Range(0, DeadLetters).Select(offset => NewDeadLetter(_baseTime.AddSeconds(offset))), processed, retried]);

        // Act
        var replayed = await Replayer.ReplayAllAsync(CancellationToken);

        // Assert
        replayed.ShouldBe(DeadLetters);
        fixture.Signal.NotifyCount.ShouldBe(1);
        var rows = await QueryAsync();
        rows.ShouldAllBe(row => row.FailedOnUtc == null);
        rows.Count(row => row.ProcessedOnUtc == null && row.RetryCount == 0).ShouldBe(DeadLetters);
        rows.Single(row => row.Id == processed.Id).ProcessedOnUtc.ShouldNotBeNull();
        rows.Single(row => row.Id == retried.Id).RetryCount.ShouldBe(2);
    }

    [Fact]
    public async Task ReplayByIdResetsOnlyTheGivenDeadLetteredRows()
    {
        // Arrange
        var chosen = NewDeadLetter(_baseTime);
        var other = NewDeadLetter(_baseTime);
        var processed = NewMessage(_baseTime);
        processed.ProcessedOnUtc = _baseTime;
        await SeedAsync([chosen, other, processed]);

        // Act
        var replayed = await Replayer.ReplayAsync([chosen.Id, processed.Id, Guid.NewGuid()], CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        var rows = await QueryAsync();
        rows.Single(row => row.Id == chosen.Id).FailedOnUtc.ShouldBeNull();
        rows.Single(row => row.Id == other.Id).FailedOnUtc.ShouldNotBeNull();
        rows.Single(row => row.Id == processed.Id).ProcessedOnUtc.ShouldNotBeNull();
    }

    private async Task RelayAsync(Func<OutboxMessageData, CancellationToken, Task<string?>> dispatch, int maxRetries)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOutboxStore>().RelayBatchAsync(dispatch, CancellationToken, maxRetries: maxRetries);
    }

    private async Task SeedAsync(IEnumerable<OutboxMessage> messages)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TDbContext>();
        context.OutboxMessages.AddRange(messages);
        await context.SaveChangesAsync(CancellationToken);
        fixture.Signal.Reset();
    }

    private async Task<List<OutboxMessage>> QueryAsync()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TDbContext>().OutboxMessages.AsNoTracking().ToListAsync(CancellationToken);
    }

    private static OutboxMessage NewDeadLetter(DateTimeOffset occurredOnUtc)
    {
        var message = NewMessage(occurredOnUtc);
        message.FailedOnUtc = occurredOnUtc;
        message.RetryCount = 5;
        return message;
    }

    private static OutboxMessage NewMessage(DateTimeOffset occurredOnUtc) => new()
    {
        Type = "TestMessage",
        Content = "{}",
        OccurredOnUtc = occurredOnUtc,
        Destination = OutboxDestination.DomainEvent,
    };
}

/// <summary>
/// Runs the outbox replay cases on PostgreSQL through <c>UseNpgsql</c>.
/// </summary>
public sealed class NpgsqlOutboxDeadLetterReplayIntegrationTests(NpgsqlOutboxHostFixture fixture)
    : OutboxDeadLetterReplayIntegrationTests<NpgsqlOutboxHostFixture, NpgsqlOutboxDbContext>(fixture), IClassFixture<NpgsqlOutboxHostFixture>;

/// <summary>
/// Runs the outbox replay cases on MySQL through <c>UseMySql</c>.
/// </summary>
public sealed class MySqlOutboxDeadLetterReplayIntegrationTests(MySqlOutboxHostFixture fixture)
    : OutboxDeadLetterReplayIntegrationTests<MySqlOutboxHostFixture, MySqlOutboxDbContext>(fixture), IClassFixture<MySqlOutboxHostFixture>;

/// <summary>
/// Runs the outbox replay cases on SQL Server through <c>UseSqlServer</c>.
/// </summary>
public sealed class SqlServerOutboxDeadLetterReplayIntegrationTests(SqlServerOutboxHostFixture fixture)
    : OutboxDeadLetterReplayIntegrationTests<SqlServerOutboxHostFixture, SqlServerOutboxDbContext>(fixture), IClassFixture<SqlServerOutboxHostFixture>;
