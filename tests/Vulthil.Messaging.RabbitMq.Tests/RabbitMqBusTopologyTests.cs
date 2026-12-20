using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqBusTopologyTests : BaseUnitTestCase
{
    private const string SingleActiveConsumerArgument = "x-single-active-consumer";

    private readonly Dictionary<string, IDictionary<string, object?>> _declaredQueues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _declaredExchanges = new(StringComparer.Ordinal);

    private readonly Lazy<RabbitMqBus> _lazyTarget;
    private RabbitMqBus Target => _lazyTarget.Value;

    public RabbitMqBusTopologyTests()
    {
        var channel = GetMock<IChannel>();
        channel
            .Setup(c => c.QueueDeclareAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string queue, bool _, bool _, bool _, IDictionary<string, object?> arguments, bool _, bool _, CancellationToken _) =>
                _declaredQueues[queue] = arguments)
            .ReturnsAsync(new QueueDeclareOk("queue", 0, 0));
        channel
            .Setup(c => c.ExchangeDeclareAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string exchange, string type, bool _, bool _, IDictionary<string, object?> _, bool _, bool _, CancellationToken _) =>
                _declaredExchanges[exchange] = type)
            .Returns(Task.CompletedTask);
        channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("consumer-tag");

        GetMock<IConnection>()
            .Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channel.Object);

        Use(new RabbitMqBusStartupStatus());
        Use(new RabbitMqConsumerChannelStatus());
        Use<TimeProvider>(new FakeTimeProvider());
        Use<ILoggerFactory>(NullLoggerFactory.Instance);
        UseReal<DeliveryDispatcher>();
        Use<ILogger<RabbitMqBus>>(NullLogger<RabbitMqBus>.Instance);

        _lazyTarget = new(CreateInstance<RabbitMqBus>);
    }

    protected override ValueTask DisposeAsyncCore() => _lazyTarget.IsValueCreated ? Target.DisposeAsync() : base.DisposeAsyncCore();

    private Task DeclareTopologyAsync(IMessageConfigurationProvider provider)
    {
        Use(provider);
        return Target.StartAsync(CancellationToken);
    }

    private static IMessageConfigurationProvider ProviderConsumingOrderedEvents(
        string queueName,
        Action<IQueueConfigurator>? configureQueue = null,
        Action<IMessagingConfigurator>? configure = null)
        => TestProviders.Build(cfg =>
        {
            cfg.ConfigureQueue(queueName, queue =>
            {
                queue.AddConsumer<OrderedConsumer>();
                configureQueue?.Invoke(queue);
            });
            configure?.Invoke(cfg);
        });

    [Fact]
    public async Task AFaultExchangeWithOtherSettingsIsExplainedAndThrown()
    {
        // Arrange
        var logger = new Mock<ILogger<RabbitMqBus>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        Use(logger.Object);
        var provider = ProviderConsumingOrderedEvents("plain");
        GetMock<IChannel>()
            .Setup(c => c.ExchangeDeclareAsync(
                provider.FaultExchangeName, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED - inequivalent arg 'type'")));

        // Act
        await Should.ThrowAsync<OperationInterruptedException>(() => DeclareTopologyAsync(provider));

        // Assert
        logger.Verify(
            l => l.Log(LogLevel.Error, It.Is<EventId>(eventId => eventId.Id == 1518), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task PlainQueueIsDeclaredWithoutSingleActiveConsumerArgument()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents("plain");

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("plain");
        _declaredQueues["plain"].ShouldNotContainKey(SingleActiveConsumerArgument);
    }

    [Fact]
    public async Task ExplicitlyConfiguredQueueIsDeclaredWithSingleActiveConsumerArgument()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents("sole", configureQueue: queue => queue.UseSingleActiveConsumer());

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues["sole"][SingleActiveConsumerArgument].ShouldBe(true);
    }

    [Fact]
    public async Task FaultExchangeIsDeclaredAsADurableTopicExchange()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents("plain");

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredExchanges.ShouldContainKeyAndValue("Fault.Exchange", ExchangeType.Topic);
    }

    [Fact]
    public async Task PartitionedQueueAutomaticallyEnablesSingleActiveConsumer()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents(
            "ordered",
            configure: cfg => cfg.UsePartitioner<OrderedMessage>(new Partitioner(4), context => context.CorrelationId));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues["ordered"][SingleActiveConsumerArgument].ShouldBe(true);
    }

    [Fact]
    public async Task QueueWithOnlyAnInMemoryRetryPolicyIsDeclaredWithoutTheRetryTopology()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents("in-memory", configureQueue: queue => queue.UseRetry(retry =>
        {
            retry.Immediate(3);
            retry.InMemory();
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("in-memory");
        _declaredQueues.ShouldNotContainKey("in-memory.Retry");
        _declaredExchanges.ShouldNotContainKey("in-memory.Retry");
    }

    [Fact]
    public async Task QueueWithADelayedRetryPolicyIsDeclaredWithTheRetryTopology()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents("delayed", configureQueue: queue => queue.UseRetry(retry => retry.Immediate(3)));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("delayed.Retry");
        _declaredExchanges.ShouldContainKeyAndValue("delayed.Retry", ExchangeType.Topic);
    }

    [Fact]
    public async Task ConsumerWithADelayedRetryPolicyOnAQueueWithAnInMemoryDefaultGetsTheRetryTopology()
    {
        // Arrange
        var provider = TestProviders.Build(cfg => cfg.ConfigureQueue("mixed", queue =>
        {
            queue.UseRetry(retry =>
            {
                retry.Immediate(3);
                retry.InMemory();
            });
            queue.AddConsumer<OrderedConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(2)));
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("mixed.Retry");
    }

    [Fact]
    public async Task ConsumerWithAnInMemoryRetryPolicyOnAQueueWithADelayedDefaultGetsNoRetryTopology()
    {
        // Arrange
        var provider = TestProviders.Build(cfg => cfg.ConfigureQueue("mixed", queue =>
        {
            queue.UseRetry(retry => retry.Immediate(3));
            queue.AddConsumer<OrderedConsumer>(consumer => consumer.UseRetry(retry =>
            {
                retry.Immediate(2);
                retry.InMemory();
            }));
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("mixed");
        _declaredQueues.ShouldNotContainKey("mixed.Retry");
    }

    [Fact]
    public async Task PartitionedQueueWithADelayedRetryPolicyIsDeclaredWithoutTheRetryTopology()
    {
        // Arrange
        var provider = ProviderConsumingOrderedEvents(
            "ordered",
            configureQueue: queue => queue.UseRetry(retry => retry.Immediate(3)),
            configure: cfg => cfg.UsePartitioner<OrderedMessage>(new Partitioner(4), context => context.CorrelationId));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("ordered");
        _declaredQueues.ShouldNotContainKey("ordered.Retry");
        _declaredExchanges.ShouldNotContainKey("ordered.Retry");
    }

    [Fact]
    public async Task RequestConsumerQueueWithADelayedQueueDefaultIsDeclaredWithoutTheRetryTopology()
    {
        // Arrange
        var provider = TestProviders.Build(cfg => cfg.ConfigureQueue("quotes", queue =>
        {
            queue.UseRetry(retry => retry.Immediate(3));
            queue.AddRequestConsumer<QuoteConsumer>();
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        _declaredQueues.ShouldContainKey("quotes");
        _declaredQueues.ShouldNotContainKey("quotes.Retry");
    }

    [Fact]
    public async Task EveryConsumerTagCarriesTheFingerprintOfTheQueueBindings()
    {
        // Arrange
        var consumerTags = new List<string>();
        GetMock<IChannel>()
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string consumerTag, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer _, CancellationToken _) =>
                consumerTags.Add(consumerTag))
            .ReturnsAsync((string _, bool _, string consumerTag, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer _, CancellationToken _) => consumerTag);
        var provider = ProviderConsumingOrderedEvents("plain", configureQueue: queue => queue.ConfigureQueue(definition => definition.ChannelCount = 2));
        var definition = provider.QueueDefinitions.Single();
        var fingerprint = RabbitMqQueueTopology.Create(definition, provider, new QueueDispatchPlans(provider, definition)).Fingerprint;

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        consumerTags.Count.ShouldBe(2);
        consumerTags.ShouldAllBe(tag => RabbitMqConsumerTag.GetFingerprint(tag) == fingerprint);
        consumerTags.Distinct(StringComparer.Ordinal).Count().ShouldBe(2);
    }

    [Fact]
    public async Task TheTopologyCheckGetsEveryConsumedQueueWithItsOwnConsumerTags()
    {
        // Arrange
        IReadOnlyList<ConsumedQueue>? consumedQueues = null;
        GetMock<ITopologyCheckFactory>()
            .Setup(factory => factory.Start(It.IsAny<IConnection>(), It.IsAny<IReadOnlyList<ConsumedQueue>>()))
            .Callback((IConnection _, IReadOnlyList<ConsumedQueue> queues) => consumedQueues = queues)
            .Returns((TopologyCheck?)null);
        var provider = ProviderConsumingOrderedEvents("plain");

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        var queue = consumedQueues.ShouldNotBeNull().ShouldHaveSingleItem();
        queue.Topology.QueueName.ShouldBe("plain");
        queue.OwnConsumerTags.ShouldHaveSingleItem().ShouldStartWith($"vulthil.{queue.Topology.Fingerprint}.");
    }

    [Fact]
    public async Task AQueueWithAPrefetchCountBelowItsConcurrencyLimitLogsOneWarningForAllItsChannels()
    {
        // Arrange
        var logger = UseRecordingLogger();
        var provider = ProviderConsumingOrderedEvents("plain", configureQueue: queue => queue.ConfigureQueue(definition =>
        {
            definition.ChannelCount = 2;
            definition.PrefetchCount = 2;
            definition.ConcurrencyLimit = 4;
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        VerifyPrefetchWarning(logger, Times.Once());
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(8, 4)]
    [InlineData(0, 4)]
    public async Task AQueueWhosePrefetchCountDoesNotLimitItsConcurrencyLogsNoPrefetchWarning(int prefetchCount, int concurrencyLimit)
    {
        // Arrange
        var logger = UseRecordingLogger();
        var provider = ProviderConsumingOrderedEvents("plain", configureQueue: queue => queue.ConfigureQueue(definition =>
        {
            definition.PrefetchCount = (ushort)prefetchCount;
            definition.ConcurrencyLimit = (ushort)concurrencyLimit;
        }));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        VerifyPrefetchWarning(logger, Times.Never());
    }

    [Fact]
    public async Task APartitionedQueueLogsNoPrefetchWarningBecauseItDoesNotUseTheConcurrencyLimit()
    {
        // Arrange
        var logger = UseRecordingLogger();
        var provider = ProviderConsumingOrderedEvents(
            "ordered",
            configureQueue: queue => queue.ConfigureQueue(definition =>
            {
                definition.PrefetchCount = 2;
                definition.ConcurrencyLimit = 4;
            }),
            configure: cfg => cfg.UsePartitioner<OrderedMessage>(new Partitioner(4), context => context.CorrelationId));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        VerifyPrefetchWarning(logger, Times.Never());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(null, 0)]
    public async Task APartitionedQueueConsumedAsItIsLogsAnErrorOnlyWhenTheBrokerQueueHasNoSingleActiveConsumer(bool? brokerQueueHasIt, int expectedErrors)
    {
        // Arrange
        var logger = UseRecordingLogger();
        ConsumeChangedQueuesAsTheyAre("ordered");
        GetMock<ITopologyCheckFactory>()
            .Setup(factory => factory.HasSingleActiveConsumerAsync("ordered", It.IsAny<CancellationToken>()))
            .ReturnsAsync(brokerQueueHasIt);
        var provider = ProviderConsumingOrderedEvents(
            "ordered",
            configure: cfg => cfg.UsePartitioner<OrderedMessage>(new Partitioner(4), context => context.CorrelationId));

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        VerifySingleActiveConsumerMissingError(logger, Times.Exactly(expectedErrors));
    }

    [Fact]
    public async Task APlainQueueConsumedAsItIsDoesNotReadTheSingleActiveConsumerOfTheBrokerQueue()
    {
        // Arrange
        ConsumeChangedQueuesAsTheyAre("plain");
        var provider = ProviderConsumingOrderedEvents("plain");

        // Act
        await DeclareTopologyAsync(provider);

        // Assert
        GetMock<ITopologyCheckFactory>().Verify(
            factory => factory.HasSingleActiveConsumerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void ConsumeChangedQueuesAsTheyAre(string refusedQueue)
    {
        GetMock<ITopologyCheckFactory>().SetupGet(factory => factory.RecreatesChangedQueues).Returns(true);
        GetMock<IChannel>()
            .Setup(c => c.QueueDeclareAsync(
                refusedQueue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED - inequivalent arg 'x-queue-type'")));
    }

    private static void VerifySingleActiveConsumerMissingError(Mock<ILogger<RabbitMqBus>> logger, Times times) =>
        logger.Verify(
            l => l.Log(LogLevel.Error, It.Is<EventId>(eventId => eventId.Id == 1519), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private Mock<ILogger<RabbitMqBus>> UseRecordingLogger()
    {
        var logger = new Mock<ILogger<RabbitMqBus>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        Use(logger.Object);
        return logger;
    }

    private static void VerifyPrefetchWarning(Mock<ILogger<RabbitMqBus>> logger, Times times) =>
        logger.Verify(
            l => l.Log(LogLevel.Warning, It.Is<EventId>(eventId => eventId.Id == 1004), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    internal sealed record OrderedMessage(string Key);

    internal sealed record QuoteRequest(string Sku);

    internal sealed record Quote(string Sku);

    private sealed class OrderedConsumer : IConsumer<OrderedMessage>
    {
        public Task ConsumeAsync(IMessageContext<OrderedMessage> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class QuoteConsumer : IRequestConsumer<QuoteRequest, Quote>
    {
        public Task<Quote> ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
            => Task.FromResult(new Quote("sku"));
    }
}
