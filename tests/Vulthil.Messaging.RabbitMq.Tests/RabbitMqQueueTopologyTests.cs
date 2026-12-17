using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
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

        var definition = provider.QueueDefinitions.Single();
        return RabbitMqQueueTopology.Create(definition, provider, new QueueDispatchPlans(provider, definition));
    }

    private static RabbitMqQueueTopology CreateTopologyWith(Action<QueueDefinition> configureDefinition) =>
        CreateTopology(queue => queue.ConfigureQueue(configureDefinition));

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

    public static TheoryData<string> SettingChanges => ["classic queue", "single active consumer", "dead letter", "exchange type", "exchange argument", "exchange durability"];

    private static void ChangeSetting(QueueDefinition definition, string change)
    {
        switch (change)
        {
            case "classic queue":
                definition.IsQuorum = false;
                break;
            case "single active consumer":
                definition.SingleActiveConsumer = true;
                break;
            case "dead letter":
                definition.DeadLetter = new DeadLetterDefinition { Enabled = definition.DeadLetter is not { Enabled: true } };
                break;
            case "exchange type":
                definition.ExchangeType = MessagingExchangeType.Topic;
                break;
            case "exchange argument":
                definition.ExchangeArguments["alternate-exchange"] = "orders.unrouted";
                break;
            case "exchange durability":
                definition.ExchangeDurable = !definition.ExchangeDurable;
                break;
        }
    }

    [Theory]
    [MemberData(nameof(SettingChanges))]
    public void FingerprintChangesWhenASettingOfTheQueueOrItsExchangeChanges(string change)
    {
        // Arrange
        var first = CreateTopologyWith(_ => { });

        // Act
        var second = CreateTopologyWith(definition => ChangeSetting(definition, change));

        // Assert
        second.Fingerprint.ShouldNotBe(first.Fingerprint);
    }

    [Fact]
    public void FingerprintTellsAnArgumentValueFromTheSameTextOfAnotherType()
    {
        // Arrange
        var first = CreateTopologyWith(definition => definition.ExchangeArguments["x-flag"] = true);

        // Act
        var second = CreateTopologyWith(definition => definition.ExchangeArguments["x-flag"] = "True");

        // Assert
        second.Fingerprint.ShouldNotBe(first.Fingerprint);
    }

    [Fact]
    public void FingerprintDoesNotDependOnTheExchangeArgumentOrder()
    {
        // Arrange
        var first = CreateTopologyWith(definition =>
        {
            definition.ExchangeArguments["a"] = "1";
            definition.ExchangeArguments["b"] = "2";
        });

        // Act
        var second = CreateTopologyWith(definition =>
        {
            definition.ExchangeArguments["b"] = "2";
            definition.ExchangeArguments["a"] = "1";
        });

        // Assert
        second.Fingerprint.ShouldBe(first.Fingerprint);
    }

    [Fact]
    public async Task DeclareQueueDeclaresTheQueueWithItsSettings()
    {
        // Arrange
        IDictionary<string, object?>? arguments = null;
        GetMock<IChannel>()
            .Setup(c => c.QueueDeclareAsync(QueueName, true, false, false, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, bool _, bool _, IDictionary<string, object?> declared, bool _, bool _, CancellationToken _) => arguments = declared)
            .ReturnsAsync(new QueueDeclareOk(QueueName, 0, 0));
        var topology = CreateTopologyWith(definition =>
        {
            definition.SingleActiveConsumer = true;
            definition.DeadLetter = new DeadLetterDefinition { Enabled = true };
        });

        // Act
        await topology.DeclareQueueAsync(GetMock<IChannel>().Object, CancellationToken);

        // Assert
        arguments.ShouldNotBeNull().ShouldBe(
            new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-single-active-consumer"] = true,
                ["x-dead-letter-exchange"] = $"{QueueName}.Error",
            },
            ignoreOrder: true);
    }

    [Fact]
    public void AnExclusiveClassicQueueIsExclusive()
    {
        // Act
        var topology = CreateTopologyWith(definition =>
        {
            definition.IsQuorum = false;
            definition.Exclusive = true;
        });

        // Assert
        topology.IsExclusive.ShouldBeTrue();
    }

    [Fact]
    public void AQuorumQueueIsNeverExclusive()
    {
        // Act
        var topology = CreateTopologyWith(definition => definition.Exclusive = true);

        // Assert
        topology.IsExclusive.ShouldBeFalse();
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
