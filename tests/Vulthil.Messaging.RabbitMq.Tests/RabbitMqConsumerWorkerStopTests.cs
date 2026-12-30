using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerWorkerStopTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const string HeldOrder = "order-1";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly ShutdownEventArgs ClosedByTheBroker = new(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange 'Fault.Exchange'");

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly GatedConsumer _consumer = new();
    private readonly ConcurrentQueue<string> _channelCalls = new();
    private readonly TaskCompletionSource _consumerCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _channelClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mock<IChannel> _channel;

    private IAsyncBasicConsumer? _capturedConsumer;
    private RetryPolicyDefinition? _retryPolicy;
    private bool _channelOpen = true;

    public RabbitMqConsumerWorkerStopTests()
    {
        Use<IEnumerable<IConsumeFilter<OrderMessage>>>([]);
        Use(_consumer);
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<ILogger<RabbitMqConsumerWorker>>(NullLogger<RabbitMqConsumerWorker>.Instance);
        Use<TimeProvider>(new FakeTimeProvider());
        Use(new RabbitMqConsumerChannelStatus());
        Use(_queue);
        Use(0);
        Use("consumer-tag");

        _channel = GetMock<IChannel>();
        _channel.SetupGet(c => c.IsOpen).Returns(() => _channelOpen);
        _channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string _, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
                _capturedConsumer = consumer)
            .ReturnsAsync("consumer-tag");
        _channel
            .Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((ulong deliveryTag, bool _, CancellationToken _) => _channelCalls.Enqueue($"ack {deliveryTag}"))
            .Returns(ValueTask.CompletedTask);
        _channel
            .Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((ulong deliveryTag, bool _, bool requeue, CancellationToken _) =>
                _channelCalls.Enqueue(requeue ? $"requeue {deliveryTag}" : $"nack {deliveryTag}"))
            .Returns(ValueTask.CompletedTask);
        _channel
            .Setup(c => c.BasicPublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _channelCalls.Enqueue("publish"))
            .Returns(ValueTask.CompletedTask);
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _channelCalls.Enqueue("cancel");
                _consumerCanceled.TrySetResult();
            })
            .Returns(Task.CompletedTask);
        _channel
            .Setup(c => c.DisposeAsync())
            .Callback(() =>
            {
                _channelCalls.Enqueue("close");
                _channelClosed.TrySetResult();
            })
            .Returns(ValueTask.CompletedTask);
    }

    private IReadOnlyList<string> ChannelCalls => [.. _channelCalls];

    [Fact]
    public async Task StoppingASingleActiveConsumerQueueNeverCancelsTheConsumerAndAcksTheRunningDeliveryBeforeTheChannelCloses()
    {
        // Arrange
        _queue.SingleActiveConsumer = true;
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var stop = worker.StopAsync(CancellationToken);
        var stoppedWhileTheDeliveryRan = stop.IsCompleted;
        _consumer.Release.TrySetResult();
        await stop.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        stoppedWhileTheDeliveryRan.ShouldBeFalse();
        ChannelCalls.ShouldBe(["ack 1", "close"]);
    }

    [Fact]
    public async Task StoppingANormalQueueCancelsTheConsumerAndAcksTheRunningDeliveryBeforeTheChannelCloses()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var stop = worker.StopAsync(CancellationToken);
        await _consumerCanceled.Task.WaitAsync(Patience, CancellationToken);
        var closedWhileTheDeliveryRan = _channelClosed.Task.IsCompleted;
        _consumer.Release.TrySetResult();
        await stop.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        closedWhileTheDeliveryRan.ShouldBeFalse();
        ChannelCalls.ShouldBe(["cancel", "ack 1", "close"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeliveryThatArrivesAfterTheStopBeganOnASingleActiveConsumerQueueIsNeitherConsumedNorSettled(bool partitioned)
    {
        // Arrange
        _queue.SingleActiveConsumer = !partitioned;
        var worker = await StartWorkerAsync(partitioned ? PartitionByKey : null);
        worker.BeginStop();

        // Act
        await DeliverAsync("order-2", 2);
        await worker.StopAsync(CancellationToken);

        // Assert
        _consumer.Consumed.ShouldBeEmpty();
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task ADeliveryThatArrivesAfterTheStopBeganOnANormalQueueIsRequeuedWithoutBeingConsumed()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        worker.BeginStop();

        // Act
        await DeliverAsync("order-2", 2);
        await worker.StopAsync(CancellationToken);

        // Assert
        _consumer.Consumed.ShouldBeEmpty();
        ChannelCalls.ShouldBe(["requeue 2", "cancel", "close"]);
    }

    [Fact]
    public async Task ADeliveryThatArrivesWhileTheChannelClosesIsLeftToTheCloseOnANormalQueue()
    {
        // Arrange
        Task? lateDelivery = null;
        _channel
            .Setup(c => c.DisposeAsync())
            .Returns(() =>
            {
                _channelCalls.Enqueue("close");
                lateDelivery = DeliverAsync("order-2", 2);
                return new ValueTask(lateDelivery);
            });
        var worker = await StartWorkerAsync();

        // Act
        await worker.StopAsync(CancellationToken);

        // Assert
        lateDelivery.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
        _consumer.Consumed.ShouldBeEmpty();
        ChannelCalls.ShouldBe(["cancel", "close"]);
    }

    [Fact]
    public async Task ALanedDeliveryThatHasNotStartedWhenTheStopBeginsNeverStartsAndStaysUnsettled()
    {
        // Arrange
        var worker = await StartWorkerAsync(PartitionByKey);
        await DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);
        await DeliverAsync("order-2", 2);

        // Act
        var stop = worker.StopAsync(CancellationToken);
        _consumer.Release.TrySetResult();
        await stop.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Consumed.ShouldBe([HeldOrder]);
        ChannelCalls.ShouldBe(["ack 1", "close"]);
    }

    [Fact]
    public async Task TheStopEndsAnInMemoryRetryWaitAtOnceAndLeavesTheDeliveryUnsettled()
    {
        // Arrange
        _consumer.Fails = true;
        _retryPolicy = BuildInMemoryRetryPolicy(TimeSpan.FromMinutes(5));
        _queue.SingleActiveConsumer = true;
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync("order-2", 2);

        // Act
        await worker.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.Consumed.ShouldBe(["order-2"]);
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task AtTheStopDeadlineTheRunningHandlerIsCanceledAndItsDeliveryStaysUnsettled()
    {
        // Arrange
        _queue.SingleActiveConsumer = true;
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);
        using var stopDeadline = new CancellationTokenSource();

        // Act
        var stop = worker.StopAsync(stopDeadline.Token);
        await stopDeadline.CancelAsync();
        await stop.WaitAsync(Patience, CancellationToken);
        await _channelClosed.Task.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.WasCanceled.ShouldBeTrue();
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task AStopThatReachesItsDeadlineReturnsAndClosesTheChannelOnlyAfterAHandlerThatIgnoresTheCancellation()
    {
        // Arrange
        _queue.SingleActiveConsumer = true;
        _consumer.IgnoresCancellation = true;
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);
        using var stopDeadline = new CancellationTokenSource();

        // Act
        var stop = worker.StopAsync(stopDeadline.Token);
        await stopDeadline.CancelAsync();
        await stop.WaitAsync(Patience, CancellationToken);
        var closedWhileTheHandlerRan = _channelClosed.Task.IsCompleted;
        _consumer.Release.TrySetResult();
        await _channelClosed.Task.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        closedWhileTheHandlerRan.ShouldBeFalse();
        ChannelCalls.ShouldBe(["ack 1", "close"]);
    }

    [Fact]
    public async Task DisposingDoesNotWaitForTheRunningDelivery()
    {
        // Arrange
        _queue.SingleActiveConsumer = true;
        var worker = await StartWorkerAsync();
        var delivery = DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await worker.DisposeAsync().AsTask().WaitAsync(Patience, CancellationToken);
        await _channelClosed.Task.WaitAsync(Patience, CancellationToken);
        await delivery.WaitAsync(Patience, CancellationToken);

        // Assert
        _consumer.WasCanceled.ShouldBeTrue();
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task ALaneThatFailsDuringTheDrainStillLetsTheChannelClose()
    {
        // Arrange
        _channel
            .Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromException(new InvalidOperationException("connection closed")));
        var worker = await StartWorkerAsync(PartitionByKey);
        await DeliverAsync(HeldOrder, 1);
        await _consumer.Started.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var stop = worker.StopAsync(CancellationToken);
        _consumer.Release.TrySetResult();
        await stop.WaitAsync(Patience, CancellationToken);

        // Assert
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task AFailedCancelOnAnOpenChannelStillClosesTheChannelAndIsThrownAfterTheClose()
    {
        // Arrange
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The broker did not answer the cancel."));
        var worker = await StartWorkerAsync();

        // Act
        var exception = await Should.ThrowAsync<TimeoutException>(() => worker.StopAsync(CancellationToken));

        // Assert
        exception.Message.ShouldBe("The broker did not answer the cancel.");
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task StoppingAfterTheBrokerClosedTheChannelDoesNotFailAndStillDisposesTheChannel()
    {
        // Arrange
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AlreadyClosedException(ClosedByTheBroker));
        var worker = await StartWorkerAsync();
        _channelOpen = false;

        // Act
        await Should.NotThrowAsync(() => worker.StopAsync(CancellationToken));

        // Assert
        ChannelCalls.ShouldBe(["close"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelThatClosesWhileTheCancelWaitsForItsAnswerDoesNotFailTheStop(bool recovered)
    {
        // Arrange
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _channelCalls.Enqueue("cancel"))
            .Returns(answer.Task);
        var worker = await StartWorkerAsync();
        var stop = worker.StopAsync(CancellationToken);

        // Act
        _channelOpen = recovered;
        answer.SetException(new OperationInterruptedException(ClosedByTheBroker));
        await Should.NotThrowAsync(() => stop.WaitAsync(Patience, CancellationToken));

        // Assert
        ChannelCalls.ShouldBe(["cancel", "close"]);
    }

    [Fact]
    public async Task ACancelThatFailsForAnotherReasonOnAClosedChannelDoesNotFailTheStop()
    {
        // Arrange
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _channelOpen = false)
            .ThrowsAsync(new ChannelClosedException());
        var worker = await StartWorkerAsync();

        // Act
        await Should.NotThrowAsync(() => worker.StopAsync(CancellationToken));

        // Assert
        ChannelCalls.ShouldBe(["close"]);
    }

    [Fact]
    public async Task AChannelThatAutoRecoveryAlreadyDisposedDoesNotFailTheStop()
    {
        // Arrange
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectDisposedException(nameof(IChannel)));
        var worker = await StartWorkerAsync();

        // Act & Assert
        await Should.NotThrowAsync(() => worker.StopAsync(CancellationToken));
    }

    private static void PartitionByKey(IMessagingConfigurator messaging)
        => messaging.UsePartitioner<OrderMessage>(1, context => context.Message.Key);

    private static RetryPolicyDefinition BuildInMemoryRetryPolicy(TimeSpan interval)
    {
        var configurator = new RetryPolicyConfigurator();
        configurator.SetIntervals(interval);
        configurator.InMemory();
        return configurator.Build();
    }

    private async Task<RabbitMqConsumerWorker> StartWorkerAsync(Action<IMessagingConfigurator>? configure = null)
    {
        _queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(GatedConsumer)),
            MessageType = new MessageType(typeof(OrderMessage)),
            RetryPolicy = _retryPolicy,
        });
        Use(TestProviders.Build(configure));
        Use(CreateInstance<QueueDispatchPlans>());

        var worker = CreateInstance<RabbitMqConsumerWorker>();
        await worker.StartAsync(CancellationToken);
        return worker;
    }

    private Task DeliverAsync(string orderId, ulong deliveryTag)
        => _capturedConsumer.ShouldNotBeNull().HandleBasicDeliverAsync(
            "consumer-tag",
            deliveryTag,
            false,
            QueueName,
            QueueName,
            new BasicProperties { Type = typeof(OrderMessage).FullName, Headers = new Dictionary<string, object?>() },
            JsonSerializer.SerializeToUtf8Bytes(new OrderMessage(orderId, "customer-1")),
            CancellationToken);

    public sealed record OrderMessage(string Id, string Key);

    /// <summary>
    /// Records every order it consumes and holds <see cref="HeldOrder"/> until the test releases it. It can instead
    /// fail every attempt, and the held order can ignore the cancellation of its token.
    /// </summary>
    public sealed class GatedConsumer : IConsumer<OrderMessage>
    {
        private readonly ConcurrentQueue<string> _consumed = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Fails { get; set; }

        public bool IgnoresCancellation { get; set; }

        public bool WasCanceled { get; private set; }

        public IReadOnlyList<string> Consumed => [.. _consumed];

        public async Task ConsumeAsync(IMessageContext<OrderMessage> messageContext, CancellationToken cancellationToken = default)
        {
            _consumed.Enqueue(messageContext.Message.Id);
            if (Fails)
            {
                throw new InvalidOperationException("Simulated failure.");
            }

            if (messageContext.Message.Id != HeldOrder)
            {
                return;
            }

            Started.TrySetResult();
            try
            {
                await (IgnoresCancellation ? Release.Task : Release.Task.WaitAsync(cancellationToken));
            }
            catch (OperationCanceledException)
            {
                WasCanceled = true;
                throw;
            }
        }
    }
}
