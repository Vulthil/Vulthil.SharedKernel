using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Inbox;
using Vulthil.Messaging.Inbox.Cosmos;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Exercises the Cosmos idempotency store against the real Cosmos emulator (through the
/// <see cref="CosmosWebApplicationFactory"/> pipeline): a first delivery runs the consumer and records the marker,
/// and a duplicate delivery for the same key is skipped — giving effectively-once processing.
/// </summary>
public sealed class CosmosInboxIntegrationTests(CosmosWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<CosmosWebApplicationFactory>
{
    private static readonly IMessageContext _messageContext = Mock.Of<IMessageContext>();

    [Fact]
    public async Task FirstDeliveryRunsConsumerAndRecordsMarker()
    {
        // Arrange
        const string key = "order-1";
        var store = ScopedServices.GetRequiredService<IIdempotencyStore>();

        // Act
        var processed = await store.ProcessAsync(key, _messageContext, WriteSideEffect(key), CancellationToken);

        // Assert
        processed.ShouldBeTrue();
        await ResetScopeAsync();
        var verify = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        (await verify.SideEffects.CountAsync(CancellationToken)).ShouldBe(1);
        (await verify.InboxMessages.CountAsync(CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task DuplicateDeliveryIsSkippedAndConsumerRunsOnce()
    {
        // Arrange
        const string key = "order-2";
        var firstProcessed = await ScopedServices.GetRequiredService<IIdempotencyStore>()
            .ProcessAsync(key, _messageContext, WriteSideEffect(key), CancellationToken);
        await ResetScopeAsync();

        // Act
        var consumerRanAgain = false;
        var secondProcessed = await ScopedServices.GetRequiredService<IIdempotencyStore>()
            .ProcessAsync(key, _messageContext, async () =>
            {
                consumerRanAgain = true;
                await WriteSideEffect(key)();
            }, CancellationToken);

        // Assert
        firstProcessed.ShouldBeTrue();
        secondProcessed.ShouldBeFalse();
        consumerRanAgain.ShouldBeFalse();
        await ResetScopeAsync();
        var verify = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        (await verify.SideEffects.CountAsync(CancellationToken)).ShouldBe(1);
        (await verify.InboxMessages.CountAsync(CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task HasProcessedFindsOnlyTheRecordedKey()
    {
        // Arrange
        await ScopedServices.GetRequiredService<IIdempotencyStore>()
            .ProcessAsync("order-3", _messageContext, () => Task.CompletedTask, CancellationToken);
        await ResetScopeAsync();
        var store = ScopedServices.GetRequiredService<IIdempotencyStore>();

        // Act
        var recorded = await store.HasProcessedAsync("order-3", CancellationToken);
        var unknown = await store.HasProcessedAsync("order-4", CancellationToken);

        // Assert
        recorded.ShouldBeTrue();
        unknown.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RetentionSweepSkipsAMarkerThatAnOverlappingSweepDeletedAndDeletesTheOthers(int sharedMarker)
    {
        // Arrange
        var recent = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var old = recent.AddDays(-7);
        await SeedMarkersAsync(Enumerable.Range(0, 3).Select(index => new InboxMessage
        {
            MessageId = $"order-{index}",
            ProcessedOnUtc = index == sharedMarker ? old : recent,
        }));
        var deletedByOverlappingSweep = 0;
        var overlappingSweep = new BeforeFirstSaveInterceptor(
            async () => deletedByOverlappingSweep = await SweepAsync(old.AddDays(1)));

        // Act
        var deleted = await SweepAsync(recent.AddDays(1), overlappingSweep);

        // Assert
        deletedByOverlappingSweep.ShouldBe(1);
        deleted.ShouldBe(2);
        await ResetScopeAsync();
        var verify = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        (await verify.InboxMessages.CountAsync(CancellationToken)).ShouldBe(0);
    }

    private async Task SeedMarkersAsync(IEnumerable<InboxMessage> markers)
    {
        var context = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        context.InboxMessages.AddRange(markers);
        await context.SaveChangesAsync(CancellationToken);
    }

    private async Task<int> SweepAsync(DateTimeOffset olderThanUtc, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<CosmosProbeDbContext>(
            ScopedServices.GetRequiredService<DbContextOptions<CosmosProbeDbContext>>()).AddInterceptors(interceptors).Options;
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new CosmosProbeDbContext(options))
            .AddCosmosInbox<CosmosProbeDbContext>()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().ShouldBeAssignableTo<IInboxRetentionStore>();
        return await store.DeleteProcessedAsync(olderThanUtc, 10, CancellationToken);
    }

    private Func<Task> WriteSideEffect(string key) => async () =>
    {
        var context = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        context.SideEffects.Add(new CosmosSideEffect { Id = Guid.NewGuid().ToString(), Key = key });
        await context.SaveChangesAsync(CancellationToken);
    };

    private sealed class BeforeFirstSaveInterceptor(Func<Task> beforeSave) : SaveChangesInterceptor
    {
        private bool _hasRun;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_hasRun)
            {
                _hasRun = true;
                await beforeSave();
            }

            return result;
        }
    }
}
