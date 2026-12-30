using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerWorkerClosedChannelTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const int ConsumerChannelClosedEventId = 1114;
    private const string NoFaultExchange = "NOT_FOUND - no exchange 'Fault.Exchange'";

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly RabbitMqConsumerChannelStatus _channelStatus = new();
    private readonly Mock<ILogger<RabbitMqConsumerWorker>> _logger;
    private readonly Mock<IChannel> _channel;
    private readonly Mock<IRecoverable> _recoverableChannel;

    private bool _connectionOpen = true;
    private bool _channelOpen = true;

    public RabbitMqConsumerWorkerClosedChannelTests()
    {
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use(TimeProvider.System);
        Use(_channelStatus);
        Use(_queue);
        Use(0);
        Use("consumer-tag");
        Use<Func<CancellationToken, Task>>(_ => Task.CompletedTask);

        _logger = GetMock<ILogger<RabbitMqConsumerWorker>>();
        _logger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        GetMock<IConnection>().SetupGet(connection => connection.IsOpen).Returns(() => _connectionOpen);

        _channel = GetMock<IChannel>();
        _recoverableChannel = _channel.As<IRecoverable>();
        _channel.SetupGet(channel => channel.IsOpen).Returns(() => _channelOpen);
        _channel
            .Setup(channel => channel.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("consumer-tag");
    }

    private IReadOnlyCollection<(string Queue, int ChannelIndex)> ReportedChannels => _channelStatus.GetClosedChannels();

    [Fact]
    public async Task AChannelThatTheBrokerClosesIsReportedAndLoggedOnceWithTheReason()
    {
        // Arrange
        await StartWorkerAsync();

        // Act
        await BrokerClosesTheChannelAsync();

        // Assert
        ReportedChannels.ShouldBe([(QueueName, 0)]);
        VerifyLogged(NoFaultExchange, Times.Once());
    }

    [Fact]
    public async Task AChannelThatClosesWithItsLostConnectionIsNotReportedBecauseTheClientRecoversIt()
    {
        // Arrange
        await StartWorkerAsync();
        _connectionOpen = false;

        // Act
        await ChannelClosesAsync(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "End of stream"));

        // Assert
        ReportedChannels.ShouldBeEmpty();
        VerifyLogged(string.Empty, Times.Never());
    }

    [Fact]
    public async Task AShutdownEventOfALostConnectionThatComesAfterTheRecoveryDoesNotReportTheOpenChannel()
    {
        // Arrange
        await StartWorkerAsync();
        await ConnectionRecoversAsync();

        // Act
        await RaiseShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));

        // Assert
        ReportedChannels.ShouldBeEmpty();
        VerifyLogged(string.Empty, Times.Never());
    }

    [Fact]
    public async Task AChannelThatTheStopClosesIsNotReported()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        _channel
            .Setup(channel => channel.DisposeAsync())
            .Returns(() => new ValueTask(ChannelClosesAsync(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "Goodbye"))));

        // Act
        await worker.StopAsync(CancellationToken);

        // Assert
        _channelOpen.ShouldBeFalse();
        ReportedChannels.ShouldBeEmpty();
        VerifyLogged(string.Empty, Times.Never());
    }

    [Fact]
    public async Task AConnectionRecoveryThatOpensTheChannelTakesTheReportBack()
    {
        // Arrange
        await StartWorkerAsync();
        await BrokerClosesTheChannelAsync();

        // Act
        _channelOpen = true;
        await ConnectionRecoversAsync();

        // Assert
        ReportedChannels.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARecoveredChannelThatTheBrokerClosesAgainBeforeTheRecoveryEventStaysReported()
    {
        // Arrange
        await StartWorkerAsync();
        await BrokerClosesTheChannelAsync();

        // Act
        await BrokerClosesTheChannelAsync();
        await ConnectionRecoversAsync();

        // Assert
        ReportedChannels.ShouldBe([(QueueName, 0)]);
        VerifyLogged(NoFaultExchange, Times.Exactly(2));
    }

    [Fact]
    public async Task AStopTakesTheReportBackSoTheNextStartIsHealthy()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        await BrokerClosesTheChannelAsync();
        var reportedBeforeTheStop = ReportedChannels;

        // Act
        await worker.StopAsync(CancellationToken);

        // Assert
        reportedBeforeTheStop.ShouldBe([(QueueName, 0)]);
        ReportedChannels.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARecoveryOfAStoppedWorkersChannelDoesNotTakeBackTheReportOfTheNextWorker()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        await worker.StopAsync(CancellationToken);
        _channelStatus.ReportClosed(QueueName, 0);

        // Act
        await ConnectionRecoversAsync();

        // Assert
        ReportedChannels.ShouldBe([(QueueName, 0)]);
    }

    private Task BrokerClosesTheChannelAsync() => ChannelClosesAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, NoFaultExchange));

    private Task ChannelClosesAsync(ShutdownEventArgs reason)
    {
        _channelOpen = false;
        return RaiseShutdownAsync(reason);
    }

    private Task RaiseShutdownAsync(ShutdownEventArgs reason)
        => _channel.RaiseAsync(channel => channel.ChannelShutdownAsync += null, _channel.Object, reason);

    private Task ConnectionRecoversAsync()
        => _recoverableChannel.RaiseAsync(channel => channel.RecoveryAsync += null, _channel.Object, new AsyncEventArgs());

    private void VerifyLogged(string reason, Times times)
        => _logger.Verify(
            logger => logger.Log(
                LogLevel.Error,
                It.Is<EventId>(id => id.Id == ConsumerChannelClosedEventId),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains(reason)),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private async Task<RabbitMqConsumerWorker> StartWorkerAsync()
    {
        _queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(OrderConsumer)),
            MessageType = new MessageType(typeof(OrderMessage)),
        });
        Use(TestProviders.Build());
        Use(CreateInstance<QueueDispatchPlans>());

        var worker = CreateInstance<RabbitMqConsumerWorker>();
        await worker.StartAsync(CancellationToken);
        return worker;
    }

    public sealed record OrderMessage(string Id);

    public sealed class OrderConsumer : IConsumer<OrderMessage>
    {
        public Task ConsumeAsync(IMessageContext<OrderMessage> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
