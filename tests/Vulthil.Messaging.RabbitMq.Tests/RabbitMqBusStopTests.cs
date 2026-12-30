using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqBusStopTests : BaseUnitTestCase
{
    private readonly List<ConsumerChannel> _consumerChannels = [];
    private readonly Lazy<RabbitMqBus> _lazyTarget;
    private int _handlerHits;
    private Func<CancellationToken, Task> _consume = _ => Task.CompletedTask;

    private RabbitMqBus Target => _lazyTarget.Value;

    public RabbitMqBusStopTests()
    {
        GetMock<IConnection>()
            .Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateChannel);

        Use(new RabbitMqBusStartupStatus());
        Use(new RabbitMqConsumerChannelStatus());
        Use<TimeProvider>(new FakeTimeProvider());
        Use<ILoggerFactory>(NullLoggerFactory.Instance);
        Use<ILogger<RabbitMqBus>>(NullLogger<RabbitMqBus>.Instance);
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use(new RecordingConsumer(cancellationToken =>
        {
            Interlocked.Increment(ref _handlerHits);
            return _consume(cancellationToken);
        }));
        Use<IEnumerable<IConsumeFilter<TestMessage>>>([]);

        _lazyTarget = new(CreateInstance<RabbitMqBus>);
    }

    protected override ValueTask DisposeAsyncCore() => _lazyTarget.IsValueCreated ? Target.DisposeAsync() : base.DisposeAsyncCore();

    [Fact]
    public async Task StoppingCancelsEveryConsumerAndClosesItsChannel()
    {
        // Arrange
        UseQueues("orders", "invoices");
        await Target.StartAsync(CancellationToken);

        // Act
        await Target.StopAsync(CancellationToken);

        // Assert
        _consumerChannels.Count.ShouldBe(2);
        _consumerChannels.ShouldAllBe(channel => channel.Cancels == 1 && channel.Disposals == 1);
    }

    [Fact]
    public async Task StartingAfterAStopConsumesAgainThroughNewConsumersOnly()
    {
        // Arrange
        UseQueues("orders");
        await Target.StartAsync(CancellationToken);
        await Target.StopAsync(CancellationToken);

        // Act
        await Target.StartAsync(CancellationToken);
        await DeliverAsync(_consumerChannels[^1]);

        // Assert
        _consumerChannels.Count.ShouldBe(2);
        _consumerChannels[0].Disposals.ShouldBe(1);
        _consumerChannels[1].Disposals.ShouldBe(0);
        _handlerHits.ShouldBe(1);
    }

    [Fact]
    public async Task AConsumerThatFailsToStopStillLetsTheOthersStopAndIsNotKeptForTheNextStart()
    {
        // Arrange
        UseQueues("orders", "invoices");
        await Target.StartAsync(CancellationToken);
        _consumerChannels[0].Mock
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The cancel failed."));

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(() => Target.StopAsync(CancellationToken));
        await Target.StartAsync(CancellationToken);
        await Target.StopAsync(CancellationToken);

        // Assert
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
        _consumerChannels[0].Disposals.ShouldBe(1);
        _consumerChannels[1].Disposals.ShouldBe(1);
        _consumerChannels.Count.ShouldBe(4);
        _consumerChannels[0].Cancels.ShouldBe(1);
        _consumerChannels[2].Cancels.ShouldBe(1);
        _consumerChannels[3].Cancels.ShouldBe(1);
    }

    [Fact]
    public async Task StoppingASingleActiveConsumerQueueClosesItsChannelWithoutCancelingTheConsumer()
    {
        // Arrange
        UseQueues(queue => queue.UseSingleActiveConsumer(), "orders");
        await Target.StartAsync(CancellationToken);

        // Act
        await Target.StopAsync(CancellationToken);

        // Assert
        _consumerChannels.ShouldHaveSingleItem().Cancels.ShouldBe(0);
        _consumerChannels[0].Disposals.ShouldBe(1);
    }

    [Fact]
    public async Task EveryConsumerIsStoppingBeforeTheFirstChannelCloses()
    {
        // Arrange
        UseQueues(queue => queue.UseSingleActiveConsumer().ConfigureQueue(definition => definition.ChannelCount = 2), "orders");
        await Target.StartAsync(CancellationToken);
        var sibling = _consumerChannels[1];
        _consumerChannels[0].Mock
            .Setup(c => c.DisposeAsync())
            .Returns(() => new ValueTask(DeliverAsync(sibling)));

        // Act
        await Target.StopAsync(CancellationToken);

        // Assert
        _handlerHits.ShouldBe(0);
    }

    [Fact]
    public async Task StoppingStopsEveryConsumerAtTheSameTimeAndWaitsForTheRunningDeliveriesUntilTheDeadline()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoicesClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _consume = async cancellationToken =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        UseQueues("orders", "invoices");
        await Target.StartAsync(CancellationToken);
        _consumerChannels[1].Mock
            .Setup(c => c.DisposeAsync())
            .Callback(() => invoicesClosed.TrySetResult())
            .Returns(ValueTask.CompletedTask);
        var delivery = DeliverAsync(_consumerChannels[0]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        using var stopDeadline = new CancellationTokenSource();

        // Act
        var stop = Target.StopAsync(stopDeadline.Token);
        await invoicesClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        var ordersClosedWhenInvoicesClosed = _consumerChannels[0].Disposals;
        var stoppedBeforeTheDeadline = stop.IsCompleted;
        await stopDeadline.CancelAsync();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        await delivery.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);

        // Assert
        ordersClosedWhenInvoicesClosed.ShouldBe(0);
        stoppedBeforeTheDeadline.ShouldBeFalse();
    }

    private void UseQueues(params string[] queueNames) => UseQueues(_ => { }, queueNames);

    private void UseQueues(Action<IQueueConfigurator> configure, params string[] queueNames) =>
        Use(TestProviders.Build(cfg =>
        {
            foreach (var queueName in queueNames)
            {
                cfg.ConfigureQueue(queueName, queue =>
                {
                    queue.AddConsumer<RecordingConsumer>();
                    configure(queue);
                });
            }
        }));

    private static Task DeliverAsync(ConsumerChannel channel) =>
        channel.Consumer!.HandleBasicDeliverAsync(
            "consumer-tag",
            1,
            false,
            "orders",
            "orders",
            new BasicProperties { Type = typeof(TestMessage).FullName, Headers = new Dictionary<string, object?>() },
            JsonSerializer.SerializeToUtf8Bytes(new TestMessage("payload")),
            CancellationToken.None);

    private IChannel CreateChannel()
    {
        var channel = new ConsumerChannel();
        channel.Mock
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string _, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
            {
                channel.Consumer = consumer;
                lock (_consumerChannels)
                {
                    _consumerChannels.Add(channel);
                }
            })
            .ReturnsAsync("consumer-tag");
        return channel.Mock.Object;
    }

    internal sealed record TestMessage(string Value);

    private sealed class RecordingConsumer(Func<CancellationToken, Task> onConsume) : IConsumer<TestMessage>
    {
        public Task ConsumeAsync(IMessageContext<TestMessage> messageContext, CancellationToken cancellationToken = default)
            => onConsume(cancellationToken);
    }

    /// <summary>
    /// A mocked channel that a consumer worker started on, with the consumer it registered and how often the worker
    /// canceled that consumer and disposed the channel.
    /// </summary>
    private sealed class ConsumerChannel
    {
        public ConsumerChannel() => Mock.SetupGet(channel => channel.IsOpen).Returns(true);

        public Mock<IChannel> Mock { get; } = new();

        public IAsyncBasicConsumer? Consumer { get; set; }

        public int Cancels => Mock.Invocations.Count(invocation => invocation.Method.Name == nameof(IChannel.BasicCancelAsync));

        public int Disposals => Mock.Invocations.Count(invocation => invocation.Method.Name == nameof(IChannel.DisposeAsync));
    }
}
