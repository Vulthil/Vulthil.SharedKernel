using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqQueueDeclarationTests : BaseUnitTestCase
{
    private const string Queue = "orders";

    private readonly RabbitMqQueueTopology _topology;

    public RabbitMqQueueDeclarationTests()
    {
        var provider = TestProviders.Build(messaging => messaging.ConfigureQueue(Queue, queue => queue.AddConsumer<OrderPlacedConsumer>()));
        var definition = provider.QueueDefinitions.Single();
        _topology = RabbitMqQueueTopology.Create(definition, provider, new QueueDispatchPlans(provider, definition));

        GetMock<IConnection>()
            .Setup(connection => connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GetMock<IChannel>().Object);
    }

    private static OperationInterruptedException Refusal(ushort replyCode) =>
        new(new ShutdownEventArgs(ShutdownInitiator.Peer, replyCode, "refused by the broker"));

    private void RefuseQueueDeclare(ushort replyCode) =>
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Refusal(replyCode));

    private void RefuseExchangeDeclare() =>
        GetMock<IChannel>()
            .Setup(channel => channel.ExchangeDeclareAsync(Queue, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Refusal(406));

    private Task DeclareAsync(bool consumeChangedAsIs) =>
        RabbitMqQueueDeclaration.DeclareAsync(GetMock<IConnection>().Object, _topology, consumeChangedAsIs, NullLogger.Instance, CancellationToken);

    private void VerifyQueueBound(Times times) =>
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            times);

    [Fact]
    public async Task AQueueWithOtherSettingsIsConsumedAsItIsOnANewChannel()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        _topology.Drift.QueueDiffers.ShouldBeTrue();
        _topology.Drift.ExchangeDiffers.ShouldBeFalse();
        GetMock<IConnection>().Verify(
            connection => connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        VerifyQueueBound(Times.Once());
    }

    [Fact]
    public async Task AnExchangeWithOtherSettingsIsUsedAsItIs()
    {
        // Arrange
        RefuseExchangeDeclare();

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        _topology.Drift.ExchangeDiffers.ShouldBeTrue();
        _topology.Drift.QueueDiffers.ShouldBeFalse();
        VerifyQueueBound(Times.Once());
    }

    [Fact]
    public async Task AQueueWithOtherSettingsIsRefusedWhenTheBusDoesNotRecreateChangedQueues()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        var exception = await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: false));

        // Assert
        exception.ShutdownReason!.ReplyCode.ShouldBe((ushort)406);
        _topology.Drift.QueueDiffers.ShouldBeFalse();
        VerifyQueueBound(Times.Never());
    }

    [Fact]
    public async Task ARefusalForAnotherReasonIsThrown()
    {
        // Arrange
        RefuseQueueDeclare(405);

        // Act
        var exception = await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: true));

        // Assert
        exception.ShutdownReason!.ReplyCode.ShouldBe((ushort)405);
        _topology.Drift.QueueDiffers.ShouldBeFalse();
    }

    [Fact]
    public async Task EveryChannelIsClosed()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        GetMock<IChannel>().Verify(channel => channel.DisposeAsync(), Times.Exactly(2));
    }

    public sealed record OrderPlaced(int Id);

    public sealed class OrderPlacedConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
