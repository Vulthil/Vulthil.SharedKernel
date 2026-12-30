using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.RabbitMq.Publishing;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

/// <summary>
/// The hand-over of a failed delivery to the retry queue: the delivery is settled only when the broker confirmed the
/// retry copy, or when it is known that the broker did not store it.
/// </summary>
public sealed class RabbitMqConsumerWorkerRetryCopyTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const int DeadLetteredEventId = 1116;
    private const int RetriedInProcessEventId = 1117;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly SwitchedConsumer _consumer = new();
    private readonly SteadyConsumer _steadyConsumer = new();
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly ConcurrentQueue<string> _channelCalls = new();
    private readonly TaskCompletionSource _copyPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _copyConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _channelClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mock<ILogger<RabbitMqConsumerWorker>> _logger;

    private IAsyncBasicConsumer? _capturedConsumer;

    public RabbitMqConsumerWorkerRetryCopyTests()
    {
        Use(TestProviders.Build());
        Use<IEnumerable<IConsumeFilter<OrderMessage>>>([]);
        Use(_consumer);
        Use(_steadyConsumer);
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<TimeProvider>(_timeProvider);
        Use(new RabbitMqConsumerChannelStatus());
        Use(_queue);
        Use(0);
        Use("consumer-tag");

        _logger = GetMock<ILogger<RabbitMqConsumerWorker>>();
        _logger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var channel = GetMock<IChannel>();
        channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string _, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
                _capturedConsumer = consumer)
            .ReturnsAsync("consumer-tag");
        channel
            .Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((ulong deliveryTag, bool _, CancellationToken _) => _channelCalls.Enqueue($"ack {deliveryTag}"))
            .Returns(ValueTask.CompletedTask);
        channel
            .Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((ulong deliveryTag, bool _, bool requeue, CancellationToken _) =>
                _channelCalls.Enqueue(requeue ? $"requeue {deliveryTag}" : $"nack {deliveryTag}"))
            .Returns(ValueTask.CompletedTask);
        channel
            .Setup(c => c.BasicPublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback((string exchange, string _, bool _, BasicProperties _, ReadOnlyMemory<byte> _, CancellationToken _) =>
                _channelCalls.Enqueue($"publish {exchange}"))
            .Returns(ValueTask.CompletedTask);
        channel
            .Setup(c => c.DisposeAsync())
            .Callback(() =>
            {
                _channelCalls.Enqueue("close");
                _channelClosed.TrySetResult();
            })
            .Returns(ValueTask.CompletedTask);

        GetMock<IInternalPublisher>()
            .Setup(p => p.InternalSendAsync(It.IsAny<RabbitMqOutgoingMessage>(), It.IsAny<CancellationToken>()))
            .Returns((RabbitMqOutgoingMessage _, CancellationToken cancellationToken) =>
            {
                _copyPublished.TrySetResult();
                return _copyConfirmed.Task.WaitAsync(cancellationToken);
            });
    }

    public static TheoryData<Exception> ReasonsThatTheCopyIsNotStored =>
    [
        new PublishReturnException(1, "312 NO_ROUTE", "orders.Retry", QueueName, 312, "NO_ROUTE"),
        new PublishException(1, isReturn: false),
        new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange 'orders.Retry'")),
        new TimeoutException("No channel was opened."),
    ];

    private IReadOnlyList<string> ChannelCalls => [.. _channelCalls];

    [Fact]
    public async Task TheDeliveryIsAcknowledgedOnlyAfterTheBrokerConfirmedTheRetryCopy()
    {
        // Arrange
        await StartWorkerAsync();

        // Act
        var delivery = DeliverAsync("order-1", 1);
        await _copyPublished.Task.WaitAsync(Patience, CancellationToken);
        var callsBeforeTheConfirm = ChannelCalls;
        _copyConfirmed.SetResult();
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        callsBeforeTheConfirm.ShouldBeEmpty();
        ChannelCalls.ShouldBe(["ack 1"]);
    }

    [Fact]
    public async Task ADeliveryThatWaitsForTheConfirmDoesNotHoldUpAnotherDelivery()
    {
        // Arrange
        await StartWorkerAsync();
        var waiting = DeliverAsync("order-1", 1);
        await _copyPublished.Task.WaitAsync(Patience, CancellationToken);
        _consumer.Fails = false;

        // Act
        await DeliverAsync("order-2", 2).WaitAsync(Patience, CancellationToken);

        // Assert
        waiting.IsCompleted.ShouldBeFalse();
        ChannelCalls.ShouldBe(["ack 2"]);
    }

    [Theory]
    [MemberData(nameof(ReasonsThatTheCopyIsNotStored), DisableDiscoveryEnumeration = true)]
    public async Task WithADeadLetterQueueADeliveryWhoseRetryCopyIsNotStoredIsNackedForItAndLogged(Exception reason)
    {
        // Arrange
        UseADeadLetterQueue();
        _copyConfirmed.SetException(reason);
        await StartWorkerAsync();

        // Act
        await DeliverAsync("order-1", 1).WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Rounds.ShouldBe([0]);
        ChannelCalls.ShouldBe(["nack 1"]);
        VerifyLogged(DeadLetteredEventId, reason);
    }

    [Theory]
    [MemberData(nameof(ReasonsThatTheCopyIsNotStored), DisableDiscoveryEnumeration = true)]
    public async Task WithoutADeadLetterQueueADeliveryWhoseRetryCopyIsNotStoredIsRetriedInTheProcessAfterTheRetryDelay(Exception reason)
    {
        // Arrange
        _copyConfirmed.SetException(reason);
        await StartWorkerAsync();

        // Act
        var delivery = DeliverAsync("order-1", 1);
        _consumer.Fails = false;
        _timeProvider.Advance(RetryDelay - TimeSpan.FromSeconds(1));
        var roundsBeforeTheDelay = _consumer.Rounds;
        var callsBeforeTheDelay = ChannelCalls;
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        roundsBeforeTheDelay.ShouldBe([0]);
        callsBeforeTheDelay.ShouldBeEmpty();
        _consumer.Rounds.ShouldBe([0, 1]);
        ChannelCalls.ShouldBe(["ack 1"]);
        VerifyLogged(RetriedInProcessEventId, reason);
    }

    [Fact]
    public async Task TheRetryInTheProcessRunsOnlyTheConsumersThatFailed()
    {
        // Arrange
        RegisterConsumer<SteadyConsumer>();
        _copyConfirmed.SetException(new PublishException(1, isReturn: false));
        await StartWorkerAsync();

        // Act
        var delivery = DeliverAsync("order-1", 1);
        _consumer.Fails = false;
        _timeProvider.Advance(RetryDelay);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Rounds.ShouldBe([0, 1]);
        _steadyConsumer.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task TheRetriesInTheProcessEndWithTheRetryBudgetAndThenTheConsumerHasFailedForGood()
    {
        // Arrange
        _copyConfirmed.SetException(new PublishException(1, isReturn: false));
        await StartWorkerAsync();

        // Act
        var delivery = DeliverAsync("order-1", 1);
        _timeProvider.Advance(RetryDelay);
        _timeProvider.Advance(RetryDelay);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Rounds.ShouldBe([0, 1, 2]);
        ChannelCalls.ShouldBe(["publish Fault.Exchange", "nack 1"]);
        GetMock<IInternalPublisher>().Verify(
            p => p.InternalSendAsync(It.IsAny<RabbitMqOutgoingMessage>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TheStopEndsTheWaitForARetryInTheProcessAndLeavesTheDeliveryUnsettled()
    {
        // Arrange
        _copyConfirmed.SetException(new PublishException(1, isReturn: false));
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync("order-1", 1);

        // Act
        await worker.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Rounds.ShouldBe([0]);
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task AConfirmThatArrivesBeforeTheStopDeadlineStillAcknowledgesTheDelivery()
    {
        // Arrange
        UseADeadLetterQueue();
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync("order-1", 1);
        await _copyPublished.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var stop = worker.StopAsync(CancellationToken);
        var stoppedBeforeTheConfirm = stop.IsCompleted;
        _copyConfirmed.SetResult();
        await stop.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        stoppedBeforeTheConfirm.ShouldBeFalse();
        ChannelCalls.ShouldBe(["ack 1", "close"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheStopDeadlineEndsTheWaitForTheConfirmAndLeavesTheDeliveryUnsettled(bool hasDeadLetterQueue)
    {
        // Arrange
        if (hasDeadLetterQueue)
        {
            UseADeadLetterQueue();
        }

        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync("order-1", 1);
        await _copyPublished.Task.WaitAsync(Patience, CancellationToken);
        using var stopDeadline = new CancellationTokenSource();

        // Act
        var stop = worker.StopAsync(stopDeadline.Token);
        await stopDeadline.CancelAsync();
        await stop.WaitAsync(Patience, CancellationToken);
        await _channelClosed.Task.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        ChannelCalls.ShouldBe(["close"]);
        _consumer.Rounds.ShouldBe([0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACopyThatFailsBecauseTheConnectionIsLostLeavesTheDeliveryUnsettled(bool hasDeadLetterQueue)
    {
        // Arrange
        if (hasDeadLetterQueue)
        {
            UseADeadLetterQueue();
        }

        using var channelShutdown = new CancellationTokenSource();
        await StartWorkerAsync();
        var delivery = DeliverAsync("order-1", 1, channelShutdown.Token);
        await _copyPublished.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await channelShutdown.CancelAsync();
        _copyConfirmed.TrySetException(new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "End of stream")));
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        ChannelCalls.ShouldBeEmpty();
        _consumer.Rounds.ShouldBe([0]);
    }

    private void UseADeadLetterQueue() => _queue.DeadLetter = new DeadLetterDefinition { Enabled = true };

    private void VerifyLogged(int eventId, Exception exception)
        => _logger.Verify(
            logger => logger.Log(LogLevel.Error, It.Is<EventId>(id => id.Id == eventId), It.IsAny<It.IsAnyType>(), exception, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

    private void RegisterConsumer<TConsumer>()
        where TConsumer : class, IConsumer<OrderMessage>
    {
        var retryPolicy = new RetryPolicyConfigurator();
        retryPolicy.SetIntervals(RetryDelay, RetryDelay);
        _queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(TConsumer)),
            MessageType = new MessageType(typeof(OrderMessage)),
            RetryPolicy = retryPolicy.Build(),
        });
    }

    private async Task<RabbitMqConsumerWorker> StartWorkerAsync()
    {
        RegisterConsumer<SwitchedConsumer>();
        Use(CreateInstance<QueueDispatchPlans>());

        var worker = CreateInstance<RabbitMqConsumerWorker>();
        await worker.StartAsync(CancellationToken);
        return worker;
    }

    private Task DeliverAsync(string orderId, ulong deliveryTag, CancellationToken? channelShutdown = null)
        => _capturedConsumer.ShouldNotBeNull().HandleBasicDeliverAsync(
            "consumer-tag",
            deliveryTag,
            false,
            QueueName,
            QueueName,
            new BasicProperties { Type = typeof(OrderMessage).FullName, Headers = new Dictionary<string, object?>() },
            JsonSerializer.SerializeToUtf8Bytes(new OrderMessage(orderId)),
            channelShutdown ?? CancellationToken);

    public sealed record OrderMessage(string Id);

    /// <summary>
    /// Records the retry round of every attempt, and fails until the test repairs it.
    /// </summary>
    public sealed class SwitchedConsumer : IConsumer<OrderMessage>
    {
        private readonly ConcurrentQueue<int> _rounds = new();

        public bool Fails { get; set; } = true;

        public IReadOnlyList<int> Rounds => [.. _rounds];

        public Task ConsumeAsync(IMessageContext<OrderMessage> messageContext, CancellationToken cancellationToken = default)
        {
            _rounds.Enqueue(messageContext.RetryCount);
            return Fails ? throw new InvalidOperationException("Simulated failure.") : Task.CompletedTask;
        }
    }

    public sealed class SteadyConsumer : IConsumer<OrderMessage>
    {
        public int Attempts { get; private set; }

        public Task ConsumeAsync(IMessageContext<OrderMessage> messageContext, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return Task.CompletedTask;
        }
    }
}
