using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.RabbitMq.Publishing;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqPublisherTests : BaseUnitTestCase
{
    private readonly Lazy<RabbitMqPublisher> _lazyTarget;
    private readonly Mock<IChannel> _channelMock;
    private readonly Mock<IMessageConfigurationProvider> _messageConfigurationProviderMock;

    private RabbitMqPublisher Target => _lazyTarget.Value;

    public RabbitMqPublisherTests()
    {
        var logger = GetMock<ILogger<RabbitMqPublisher>>().Object;
        _channelMock = GetMock<IChannel>();
        // Setup BasicPublishAsync with ReadOnlyMemory<byte> for the body parameter
        _channelMock.Setup(x => x.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);

        var connectionMock = GetMock<IConnection>();
        connectionMock.Setup(x => x.CreateChannelAsync(
            It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_channelMock.Object);
        _messageConfigurationProviderMock = GetMock<IMessageConfigurationProvider>();
        _messageConfigurationProviderMock.Setup(x => x.GetMessageConfiguration(It.IsAny<Type>()))
            .Returns<Type>(t => new MessageConfiguration(t.FullName!));

        Use(logger);
        Use(Options.Create(new RabbitMqTransportOptions { PublishChannelPoolSize = 1 }));
        UseReal<RabbitMqChannelPool>();
        _lazyTarget = new(CreateInstance<RabbitMqPublisher>);
    }

    [Fact]
    public async Task PublishAsyncWithValidMessagePublishesSuccessfully()
    {
        // Arrange
        var message = new TestMessage { Content = "test" };

        // Act
        await Target.PublishAsync(message, new PublishContext(), CancellationToken);

        // Assert — publish is pub/sub, so it is not mandatory (zero subscribers is normal).
        _channelMock.Verify(x => x.BasicPublishAsync(
            typeof(TestMessage).FullName!,
            string.Empty,
            false,
            It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(),
            CancellationToken), Times.Once);
    }

    [Fact]
    public async Task APublishToAnExchangeWithOtherSettingsIsExplainedAndThrown()
    {
        // Arrange
        var logger = new Mock<ILogger<RabbitMqPublisher>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        Use(logger.Object);
        _channelMock
            .Setup(x => x.ExchangeDeclareAsync(
                typeof(TestMessage).FullName!, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED - inequivalent arg 'type'")));

        // Act
        await Should.ThrowAsync<OperationInterruptedException>(() => Target.PublishAsync(new TestMessage { Content = "test" }, new PublishContext(), CancellationToken));

        // Assert
        logger.Verify(
            l => l.Log(LogLevel.Error, It.Is<EventId>(eventId => eventId.Id == 1517), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishAsyncWithNullMessageThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => Target.PublishAsync(null!, new PublishContext(), CancellationToken));
    }

    [Fact]
    public async Task SendKeepsAStillOpenChannelWhenThePublishThrows()
    {
        // Arrange — an unroutable mandatory send throws, but the channel stays open (a return/nack does not fault it).
        _channelMock.Setup(x => x.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("returned"));
        _channelMock.SetupGet(channel => channel.IsOpen).Returns(true);

        // Act
        await Should.ThrowAsync<InvalidOperationException>(
            () => Target.InternalSendAsync(new RabbitMqOutgoingMessage(string.Empty, "some-queue", Mandatory: true, new BasicProperties(), ReadOnlyMemory<byte>.Empty), CancellationToken));

        // Assert — a still-open channel is returned to the pool, not disposed.
        _channelMock.Verify(channel => channel.DisposeAsync(), Times.Never);
    }

    [Fact]
    public async Task SendDiscardsAChannelThatFaultedClosed()
    {
        // Arrange — the publish throws and the channel is closed (a genuine fault).
        _channelMock.Setup(x => x.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("faulted"));
        _channelMock.SetupGet(channel => channel.IsOpen).Returns(false);

        // Act
        await Should.ThrowAsync<InvalidOperationException>(
            () => Target.InternalSendAsync(new RabbitMqOutgoingMessage(string.Empty, "some-queue", Mandatory: true, new BasicProperties(), ReadOnlyMemory<byte>.Empty), CancellationToken));

        // Assert — a faulted (closed) channel is discarded.
        _channelMock.Verify(channel => channel.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task PublishDeclaresTheExchangeOnceForRepeatedPublishes()
    {
        // Act
        await Target.PublishAsync(new TestMessage(), new PublishContext(), CancellationToken);
        await Target.PublishAsync(new TestMessage(), new PublishContext(), CancellationToken);

        // Assert
        VerifyExchangeDeclared(Times.Once());
    }

    [Fact]
    public async Task PublishDeclaresTheExchangeAgainAfterAFailedPublish()
    {
        // Arrange
        _channelMock.SetupSequence(x => x.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromException(new InvalidOperationException("exchange gone")))
            .Returns(ValueTask.CompletedTask);
        await Should.ThrowAsync<InvalidOperationException>(() => Target.PublishAsync(new TestMessage(), new PublishContext(), CancellationToken));

        // Act
        await Target.PublishAsync(new TestMessage(), new PublishContext(), CancellationToken);

        // Assert
        VerifyExchangeDeclared(Times.Exactly(2));
    }

    [Theory]
    [InlineData("RabbitMQ", "4.4.0")]
    [InlineData("RabbitMQ", "4.4.0-rc.1")]
    [InlineData("RabbitMQ", "4.10.2+build")]
    [InlineData("RabbitMQ", "5.0.0")]
    public async Task AMessageWithADeliveryTimeIsPublishedToABrokerThatHoldsIt(string product, string version)
    {
        // Arrange
        UseBroker(product, version);

        // Act
        await Target.PublishAsync(new TestMessage(), DelayedContext(), CancellationToken);

        // Assert
        VerifyPublished(Times.Once());
    }

    [Theory]
    [InlineData("RabbitMQ", "4.3.9")]
    [InlineData("RabbitMQ", "3.13.7")]
    [InlineData("RabbitMQ", "unknown")]
    [InlineData("LavinMQ", "4.4.0")]
    [InlineData(null, null)]
    public async Task AMessageWithADeliveryTimeIsRefusedForABrokerThatWouldDeliverItAtOnce(string? product, string? version)
    {
        // Arrange
        UseBroker(product, version);

        // Act
        var exception = await Should.ThrowAsync<NotSupportedException>(() => Target.PublishAsync(new TestMessage(), DelayedContext(), CancellationToken));

        // Assert
        exception.Message.ShouldContain(product ?? "unknown");
        exception.Message.ShouldContain("RabbitMQ 4.4");
        VerifyPublished(Times.Never());
    }

    [Fact]
    public async Task ASendWithADeliveryTimeIsRefusedForABrokerThatWouldDeliverItAtOnce()
    {
        // Arrange
        UseBroker("RabbitMQ", "4.2.9");
        var send = RabbitMqOutgoingMessages.Send(
            new TestMessage(), DelayedContext(), new MessageConfiguration("orders"), "billing", new JsonSerializerOptions());

        // Act & Assert
        await Should.ThrowAsync<NotSupportedException>(() => Target.InternalSendAsync(send.Message, CancellationToken));
        VerifyPublished(Times.Never());
    }

    [Fact]
    public async Task TheBrokerIsCheckedAtEachPublishBecauseARecoveredConnectionCanReachAnotherOne()
    {
        // Arrange
        UseBroker("RabbitMQ", "4.4.0");
        await Target.PublishAsync(new TestMessage(), DelayedContext(), CancellationToken);
        UseBroker("RabbitMQ", "4.2.9");

        // Act & Assert
        await Should.ThrowAsync<NotSupportedException>(() => Target.PublishAsync(new TestMessage(), DelayedContext(), CancellationToken));
        VerifyPublished(Times.Once());
    }

    private void UseBroker(string? product, string? version)
        => GetMock<IConnection>()
            .SetupGet(connection => connection.ServerProperties)
            .Returns(product is null || version is null
                ? null
                : new Dictionary<string, object?> { ["product"] = Encoding.UTF8.GetBytes(product), ["version"] = Encoding.UTF8.GetBytes(version) });

    private static PublishContext DelayedContext()
    {
        var context = new PublishContext();
        context.SetDeliveryTime(DateTimeOffset.UnixEpoch);
        return context;
    }

    private void VerifyPublished(Times times)
        => _channelMock.Verify(x => x.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), times);

    private void VerifyExchangeDeclared(Times times)
        => _channelMock.Verify(x => x.ExchangeDeclareAsync(
            typeof(TestMessage).FullName!, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), times);

    private sealed class TestMessage
    {
        public string Content { get; set; } = string.Empty;
    }
}
