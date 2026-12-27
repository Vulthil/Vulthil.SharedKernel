using System.Net;
using System.Text;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Management;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqManagementClientTests : BaseUnitTestCase
{
    private const string QueuePath = "/api/queues/%2F/orders%2Feu";

    private readonly FakeManagementApi _api = new();
    private readonly Lazy<RabbitMqManagementClient> _lazyTarget;
    private RabbitMqManagementClient Target => _lazyTarget.Value;

    public RabbitMqManagementClientTests()
    {
        var factory = new ConnectionFactory { HostName = "broker.local", UserName = "orders-service", Password = "amqp-secret", VirtualHost = "/" };
        _lazyTarget = new(() => new RabbitMqManagementClient(RabbitMqManagementEndpoint.Create(null, factory), _api));
    }

    protected override ValueTask DisposeAsyncCore()
    {
        if (_lazyTarget.IsValueCreated)
        {
            Target.Dispose();
        }

        _api.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task ConsumerTagsComeFromTheConsumerDetailsOfTheEscapedQueuePath()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders/eu","consumer_details":[{"consumer_tag":"vulthil.a.1"},{"consumer_tag":"amq.ctag-2"}]}""");

        // Act
        var tags = await Target.GetConsumerTagsAsync("orders/eu", CancellationToken);

        // Assert
        tags.ShouldBe(["vulthil.a.1", "amq.ctag-2"]);
    }

    [Fact]
    public async Task ConsumerTagsAreNullWhenTheQueueHasNoConsumerDetails()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders/eu"}""");

        // Act
        var tags = await Target.GetConsumerTagsAsync("orders/eu", CancellationToken);

        // Assert
        tags.ShouldBeNull();
    }

    [Fact]
    public async Task AQueueWithTheSingleActiveConsumerArgumentIsListedWithItsCountsAndASingleActiveConsumer()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders/eu","messages":3,"messages_delayed":2,"arguments":{"x-queue-type":"quorum","x-single-active-consumer":true}}""");

        // Act
        var queue = await Target.GetQueueAsync("orders/eu", CancellationToken);

        // Assert
        queue.ShouldBe(new ManagementQueue(Messages: 3, MessagesDelayed: 2, SingleActiveConsumer: true));
    }

    [Fact]
    public async Task AQueueWithoutTheSingleActiveConsumerArgumentIsListedWithoutOne()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders/eu","arguments":{"x-queue-type":"classic"}}""");

        // Act
        var queue = await Target.GetQueueAsync("orders/eu", CancellationToken);

        // Assert
        queue.ShouldBe(new ManagementQueue(Messages: null, MessagesDelayed: null, SingleActiveConsumer: false));
    }

    [Fact]
    public async Task AQueueThatDoesNotExistIsNull()
    {
        // Act
        var queue = await Target.GetQueueAsync("orders/eu", CancellationToken);

        // Assert
        queue.ShouldBeNull();
    }

    [Fact]
    public async Task QueueArgumentsAreListedByName()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders/eu","arguments":{"x-expires":3900000,"drain-retry-at":"2026-12-19T10:05:00.0000000+00:00"}}""");

        // Act
        var arguments = await Target.GetQueueArgumentsAsync("orders/eu", CancellationToken);

        // Assert
        arguments.ShouldNotBeNull();
        arguments["x-expires"].GetInt64().ShouldBe(3_900_000);
        arguments["drain-retry-at"].GetString().ShouldBe("2026-12-19T10:05:00.0000000+00:00");
    }

    [Fact]
    public async Task TheArgumentsOfAQueueThatDoesNotExistAreNull()
    {
        // Act
        var arguments = await Target.GetQueueArgumentsAsync("orders/eu", CancellationToken);

        // Assert
        arguments.ShouldBeNull();
    }

    [Fact]
    public async Task RequestsUseBasicAuthenticationWithTheAmqpLogin()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"consumer_details":[]}""");
        var expected = $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("orders-service:amqp-secret"))}";

        // Act
        await Target.GetConsumerTagsAsync("orders/eu", CancellationToken);

        // Assert
        _api.Requests.ShouldHaveSingleItem().Authorization.ShouldBe(expected);
    }

    [Fact]
    public async Task AFailedRequestThrows()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, string.Empty, HttpStatusCode.Unauthorized);

        // Act
        var get = () => Target.GetConsumerTagsAsync("orders/eu", CancellationToken);

        // Assert
        await get.ShouldThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task BindingsIntoTheQueueComeFromTheQueueAndFromTheExchangeOfTheSameName()
    {
        // Arrange
        _api
            .Respond(HttpMethod.Get, $"{QueuePath}/bindings", """
                [{"source":"","destination":"orders/eu","destination_type":"queue","routing_key":"orders/eu","arguments":{},"properties_key":"orders%2Feu"},
                 {"source":"orders/eu","destination":"orders/eu","destination_type":"queue","routing_key":"","arguments":{},"properties_key":"~"}]
                """)
            .Respond(HttpMethod.Get, "/api/exchanges/%2F/orders%2Feu/bindings/destination", """
                [{"source":"OrderPlaced","destination":"orders/eu","destination_type":"exchange","routing_key":"placed.#","arguments":{"x-match":"all"},"properties_key":"placed.%23~abc"}]
                """);

        // Act
        var bindings = await Target.GetBindingsIntoAsync("orders/eu", CancellationToken);

        // Assert
        bindings.Count.ShouldBe(3);
        bindings[2].Source.ShouldBe("OrderPlaced");
        bindings[2].DestinationKind.ShouldBe(RabbitMqBindingDestination.Exchange);
        bindings[2].RoutingKey.ShouldBe("placed.#");
        bindings[2].HasArguments.ShouldBeTrue();
        bindings[2].PropertiesKey.ShouldBe("placed.%23~abc");
    }

    [Fact]
    public async Task BindingsIntoTheQueueHoldEachBindingOnceWhenTheExchangeListAlsoHoldsTheQueueBindings()
    {
        // Arrange
        const string queueBinding = """{"source":"orders/eu","destination":"orders/eu","destination_type":"queue","routing_key":"","arguments":{},"properties_key":"~"}""";
        _api
            .Respond(HttpMethod.Get, $"{QueuePath}/bindings", $"[{queueBinding}]")
            .Respond(HttpMethod.Get, "/api/exchanges/%2F/orders%2Feu/bindings/destination", $$"""
                [{{queueBinding}},
                 {"source":"OrderPlaced","destination":"orders/eu","destination_type":"exchange","routing_key":"","arguments":{},"properties_key":"~"}]
                """);

        // Act
        var bindings = await Target.GetBindingsIntoAsync("orders/eu", CancellationToken);

        // Assert
        bindings.Select(binding => (binding.Source, binding.DestinationKind)).ShouldBe(
        [
            ("orders/eu", RabbitMqBindingDestination.Queue),
            ("OrderPlaced", RabbitMqBindingDestination.Exchange),
        ]);
    }

    [Theory]
    [InlineData("queue", "orders.%23%2Feu", "/api/bindings/%2F/e/legacy%2Forders/q/orders%2Feu/orders.%2523%252Feu")]
    [InlineData("exchange", "orders.#/eu", "/api/bindings/%2F/e/legacy%2Forders/e/orders%2Feu/orders.%23%2Feu")]
    public async Task DeleteSendsThePropertiesKeyEscapedLikeAName(string destinationType, string propertiesKey, string expectedPath)
    {
        // Arrange
        _api.Respond(HttpMethod.Delete, expectedPath, string.Empty, HttpStatusCode.NoContent);
        var binding = new ManagementBinding("legacy/orders", "orders/eu", destinationType, "orders.#/eu", null, propertiesKey);

        // Act
        await Target.DeleteBindingAsync(binding, CancellationToken);

        // Assert
        _api.Requests.ShouldHaveSingleItem().Path.ShouldBe(expectedPath);
    }

    [Fact]
    public async Task DeletingABindingThatIsAlreadyGoneSucceeds()
    {
        // Arrange
        var binding = new ManagementBinding("legacy", "orders", "queue", string.Empty, null, "~");

        // Act
        var delete = () => Target.DeleteBindingAsync(binding, CancellationToken);

        // Assert
        await delete.ShouldNotThrowAsync();
    }

    [Fact]
    public async Task AFailedDeleteThrows()
    {
        // Arrange
        _api.Respond(HttpMethod.Delete, "/api/bindings/%2F/e/legacy/q/orders/~", string.Empty, HttpStatusCode.Forbidden);
        var binding = new ManagementBinding("legacy", "orders", "queue", string.Empty, null, "~");

        // Act
        var delete = () => Target.DeleteBindingAsync(binding, CancellationToken);

        // Assert
        await delete.ShouldThrowAsync<HttpRequestException>();
    }
}
