using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Inbox;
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

    private Func<Task> WriteSideEffect(string key) => async () =>
    {
        var context = ScopedServices.GetRequiredService<CosmosProbeDbContext>();
        context.SideEffects.Add(new CosmosSideEffect { Id = Guid.NewGuid().ToString(), Key = key });
        await context.SaveChangesAsync(CancellationToken);
    };
}
