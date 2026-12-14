using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqQueueTopologyTests : BaseUnitTestCase
{
    private const string QueueName = "orders";

    private static RabbitMqQueueTopology CreateTopology(Action<IQueueConfigurator> configureQueue, Action<IMessagingConfigurator>? configure = null)
    {
        var provider = TestProviders.Build(messaging =>
        {
            messaging.ConfigureQueue(QueueName, queue =>
            {
                queue.AddConsumer<OrderPlacedConsumer>();
                configureQueue(queue);
            });
            configure?.Invoke(messaging);
        });

        return RabbitMqQueueTopology.Create(provider.QueueDefinitions.Single(), provider);
    }

    [Fact]
    public void BindingsHoldTheQueueBindingAndOneExchangeBindingPerSubscription()
    {
        // Arrange
        var expected = new[]
        {
            new RabbitMqBinding(QueueName, RabbitMqBindingDestination.Queue, QueueName, string.Empty),
            new RabbitMqBinding(typeof(OrderPlaced).FullName!, RabbitMqBindingDestination.Exchange, QueueName, string.Empty),
            new RabbitMqBinding(typeof(OrderShipped).FullName!, RabbitMqBindingDestination.Exchange, QueueName, string.Empty),
        };

        // Act
        var topology = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>());

        // Assert
        topology.QueueName.ShouldBe(QueueName);
        topology.Bindings.ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public void BindingRoutingKeyIsTheSubscriptionRoutingKey()
    {
        // Act
        var topology = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>().Subscribe<OrderShipped>("shipped.#"));

        // Assert
        topology.Bindings.ShouldContain(new RabbitMqBinding(typeof(OrderShipped).FullName!, RabbitMqBindingDestination.Exchange, QueueName, "shipped.#"));
    }

    [Fact]
    public void BindingSourceIsTheConfiguredMessageExchange()
    {
        // Arrange
        const string exchange = "orders.shipped.v2";

        // Act
        var topology = CreateTopology(
            queue => queue.AddConsumer<OrderShippedConsumer>(),
            messaging => messaging.ConfigureMessage<OrderShipped>(message => message.Exchange = exchange));

        // Assert
        topology.Bindings.ShouldContain(new RabbitMqBinding(exchange, RabbitMqBindingDestination.Exchange, QueueName, string.Empty));
    }

    [Fact]
    public void FingerprintDoesNotDependOnTheSubscriptionOrder()
    {
        // Arrange
        var first = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>().AddConsumer<OrderCancelledConsumer>());

        // Act
        var second = CreateTopology(queue => queue.AddConsumer<OrderCancelledConsumer>().AddConsumer<OrderShippedConsumer>());

        // Assert
        second.Fingerprint.ShouldBe(first.Fingerprint);
    }

    [Fact]
    public void FingerprintChangesWhenARoutingKeyChanges()
    {
        // Arrange
        var first = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>().Subscribe<OrderShipped>("shipped.eu"));

        // Act
        var second = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>().Subscribe<OrderShipped>("shipped.us"));

        // Assert
        second.Fingerprint.ShouldNotBe(first.Fingerprint);
    }

    [Fact]
    public void FingerprintChangesWhenASubscriptionIsRemoved()
    {
        // Arrange
        var first = CreateTopology(queue => queue.AddConsumer<OrderShippedConsumer>());

        // Act
        var second = CreateTopology(_ => { });

        // Assert
        second.Fingerprint.ShouldNotBe(first.Fingerprint);
    }

    [Fact]
    public void FingerprintIsSixteenLowercaseHexCharacters()
    {
        // Act
        var topology = CreateTopology(_ => { });

        // Assert
        topology.Fingerprint.ShouldMatch("^[0-9a-f]{16}$");
    }

    [Fact]
    public async Task DeclareBindingsDeclaresEachMessageExchangeBeforeItsBinding()
    {
        // Arrange
        var calls = new List<string>();
        var channel = GetMock<IChannel>();
        channel
            .Setup(c => c.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string queue, string exchange, string routingKey, IDictionary<string, object?> _, bool _, CancellationToken _) => calls.Add($"bind queue {exchange}->{queue} '{routingKey}'"))
            .Returns(Task.CompletedTask);
        channel
            .Setup(c => c.ExchangeDeclareAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string exchange, string type, bool _, bool _, IDictionary<string, object?> _, bool _, bool _, CancellationToken _) => calls.Add($"declare {exchange} {type}"))
            .Returns(Task.CompletedTask);
        channel
            .Setup(c => c.ExchangeBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string destination, string source, string routingKey, IDictionary<string, object?> _, bool _, CancellationToken _) => calls.Add($"bind exchange {source}->{destination} '{routingKey}'"))
            .Returns(Task.CompletedTask);
        var topology = CreateTopology(
            queue => queue.AddConsumer<OrderShippedConsumer>().Subscribe<OrderShipped>("shipped.#"),
            messaging => messaging.ConfigureMessage<OrderShipped>(message => message.ExchangeType = MessagingExchangeType.Topic));
        var shipped = typeof(OrderShipped).FullName!;

        // Act
        await topology.DeclareBindingsAsync(channel.Object, CancellationToken);

        // Assert
        calls[0].ShouldBe($"bind queue {QueueName}->{QueueName} ''");
        calls.IndexOf($"declare {shipped} {ExchangeType.Topic}")
            .ShouldBeLessThan(calls.IndexOf($"bind exchange {shipped}->{QueueName} 'shipped.#'"));
        calls.IndexOf($"bind exchange {shipped}->{QueueName} 'shipped.#'").ShouldBeGreaterThanOrEqualTo(0);
    }

    public sealed record OrderPlaced(int Id);

    public sealed record OrderShipped(int Id);

    public sealed record OrderCancelled(int Id);

    public sealed class OrderPlacedConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    public sealed class OrderShippedConsumer : IConsumer<OrderShipped>
    {
        public Task ConsumeAsync(IMessageContext<OrderShipped> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    public sealed class OrderCancelledConsumer : IConsumer<OrderCancelled>
    {
        public Task ConsumeAsync(IMessageContext<OrderCancelled> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
