using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Outbox;
using Vulthil.TestHost.Data;
using Vulthil.TestHost.Probes;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Publishes a message with a delivery time inside a transaction, on the test host with its real database and its real
/// broker: the outbox row carries the time, the relay publishes the message at once, and the broker holds it.
/// </summary>
public sealed class TransactionalOutboxDeliveryTimeIntegrationTests(
    TransactionalOutboxDeliveryTimeIntegrationTests.BrokerWebApplicationFactory factory,
    ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<TransactionalOutboxDeliveryTimeIntegrationTests.BrokerWebApplicationFactory>
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private TestHostDbContext Database => ScopedServices.GetRequiredService<TestHostDbContext>();

    [Fact]
    public async Task AMessageThatTheOutboxRelaysKeepsTheDeliveryTimeOfThePublishCall()
    {
        // Arrange
        Assert.SkipUnless(factory.BrokerHoldsMessagesForLater, "The broker does not hold a message until its delivery time.");
        await factory.WaitForTheBusAsync(CancellationToken);
        var id = Guid.NewGuid();
        var deliveryTime = DateTimeOffset.UtcNow + Delay;

        // Act
        await PublishInATransactionAsync(new ProbeCreatedIntegrationEvent(id), deliveryTime);
        var relayedAt = await WaitForAsync(async cancellationToken =>
            await Database.OutboxMessages.AsNoTracking()
                .Where(message => message.Destination == OutboxDestination.Publish && message.ProcessedOnUtc != null)
                .Select(message => message.ProcessedOnUtc)
                .SingleOrDefaultAsync(cancellationToken));
        var consumedAt = await WaitForAsync(async cancellationToken =>
            await Database.ProbeSideEffects.AnyAsync(sideEffect => sideEffect.ProbeId == id, cancellationToken) ? DateTimeOffset.UtcNow : null);

        // Assert
        relayedAt.ShouldBeLessThan(deliveryTime - ClockTolerance);
        consumedAt.ShouldBeGreaterThan(deliveryTime - ClockTolerance);
    }

    private async Task PublishInATransactionAsync(ProbeCreatedIntegrationEvent message, DateTimeOffset deliveryTime)
    {
        var publisher = ScopedServices.GetRequiredService<IPublisher>();
        await ScopedServices.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(async cancellationToken =>
        {
            await publisher.PublishAsync(
                message,
                context =>
                {
                    context.SetDeliveryTime(deliveryTime);
                    return ValueTask.CompletedTask;
                },
                cancellationToken);
            return 0;
        }, CancellationToken);
    }

    private static async Task<DateTimeOffset> WaitForAsync(Func<CancellationToken, Task<DateTimeOffset?>> readTime)
    {
        var polled = await Polling.WaitAsync(
            Patience,
            async cancellationToken => await readTime(cancellationToken) is { } time
                ? Result.Success(time)
                : Result.Failure<DateTimeOffset>(Error.Failure("Outbox.NotYet", "The awaited state is not reached yet.")),
            TimeSpan.FromMilliseconds(200),
            CancellationToken);

        polled.IsSuccess.ShouldBeTrue();
        return polled.Value;
    }

    /// <summary>
    /// Boots the test host with its full composition: a database and a virtual host of its own on the shared containers.
    /// </summary>
    public sealed class BrokerWebApplicationFactory(IntegrationTestContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
    {
        public bool BrokerHoldsMessagesForLater { get; } =
            containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single().HoldsMessagesForLater;

        protected override bool ShouldUseContainer(ITestContainer container) => container is PostgreSqlTestContainer or IMessageBrokerTestContainer;

        /// <summary>
        /// Waits until the bus has declared its topology: a publish before that reaches no queue.
        /// </summary>
        public Task WaitForTheBusAsync(CancellationToken cancellationToken)
            => Services.GetRequiredService<Vulthil.Messaging.ITransport>().WaitUntilReadyAsync(cancellationToken);
    }
}
