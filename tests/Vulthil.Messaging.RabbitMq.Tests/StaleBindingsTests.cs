using System.Text.Json;
using Vulthil.Messaging.RabbitMq.Management;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class StaleBindingsTests : BaseUnitTestCase
{
    private const string Fingerprint = "0123456789abcdef";
    private const string OtherFingerprint = "fedcba9876543210";
    private const string Queue = "orders";

    private static readonly RabbitMqBinding QueueBinding = new(Queue, RabbitMqBindingDestination.Queue, Queue, string.Empty);
    private static readonly RabbitMqBinding PlacedBinding = new("OrderPlaced", RabbitMqBindingDestination.Exchange, Queue, string.Empty);

    private static ManagementBinding Live(string source, string destinationType, string routingKey = "", IReadOnlyDictionary<string, JsonElement>? arguments = null) =>
        new(source, Queue, destinationType, routingKey, arguments ?? new Dictionary<string, JsonElement>(), "~");

    [Fact]
    public void ConsumersAgreeWhenEveryTagHasTheFingerprintAndOneIsOurOwn()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);
        var otherProcess = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([own, otherProcess], 2, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeTrue();
    }

    [Fact]
    public void ConsumersDoNotAgreeWhenAConsumerRunsAnotherTopology()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([own, RabbitMqConsumerTag.Create(OtherFingerprint)], 2, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeFalse();
    }

    [Fact]
    public void ConsumersDoNotAgreeWhenAConsumerHasATagWithoutAFingerprint()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([own, "amq.ctag-6Hw3Xh1yYw3V0GfFDK0t1g"], 2, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeFalse();
    }

    [Fact]
    public void ConsumersDoNotAgreeWhenOurOwnConsumerIsNotListedYet()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([RabbitMqConsumerTag.Create(Fingerprint)], 1, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeFalse();
    }

    [Fact]
    public void ConsumersDoNotAgreeWhileTheApiListsFewerConsumersThanTheBrokerCountsLive()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([own], 2, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeFalse();
    }

    [Fact]
    public void ConsumersAgreeWhenTheApiListsTheWaitingConsumersThatTheBrokerDoesNotCountLive()
    {
        // Arrange
        var own = RabbitMqConsumerTag.Create(Fingerprint);
        var waiting = RabbitMqConsumerTag.Create(Fingerprint);

        // Act
        var agree = StaleBindings.ConsumersAgree([own, waiting], 1, new HashSet<string> { own }, Fingerprint);

        // Assert
        agree.ShouldBeTrue();
    }

    [Fact]
    public void ConsumersDoNotAgreeWhenTheQueueListsNoConsumer()
    {
        // Act
        var agree = StaleBindings.ConsumersAgree([], 0, new HashSet<string> { RabbitMqConsumerTag.Create(Fingerprint) }, Fingerprint);

        // Assert
        agree.ShouldBeFalse();
    }

    [Fact]
    public void FindReturnsTheBindingsThatTheTopologyDoesNotDeclare()
    {
        // Arrange
        var stale = Live("OrderCancelled", "exchange");
        var foreign = Live("legacy.orders", "queue", "orders.#");

        // Act
        var found = StaleBindings.Find([Live(Queue, "queue"), Live("OrderPlaced", "exchange"), stale, foreign], [QueueBinding, PlacedBinding]);

        // Assert
        found.ShouldBe([stale, foreign], ignoreOrder: true);
    }

    [Fact]
    public void FindKeepsTheDefaultExchangeBinding()
    {
        // Act
        var found = StaleBindings.Find([Live(string.Empty, "queue", Queue)], [QueueBinding]);

        // Assert
        found.ShouldBeEmpty();
    }

    [Fact]
    public void FindReturnsADeclaredBindingThatHasArguments()
    {
        // Arrange
        var withArguments = Live("OrderPlaced", "exchange", arguments: new Dictionary<string, JsonElement>
        {
            ["x-match"] = JsonSerializer.SerializeToElement("all"),
        });

        // Act
        var found = StaleBindings.Find([withArguments], [QueueBinding, PlacedBinding]);

        // Assert
        found.ShouldBe([withArguments]);
    }

    [Fact]
    public void FindKeepsABindingToAnUnknownDestinationType()
    {
        // Act
        var found = StaleBindings.Find([Live("OrderCancelled", "stream")], [QueueBinding]);

        // Assert
        found.ShouldBeEmpty();
    }

    [Fact]
    public void FindMatchesTheRoutingKeyExactly()
    {
        // Arrange
        var otherKey = Live("OrderPlaced", "exchange", "placed.eu");

        // Act
        var found = StaleBindings.Find([otherKey], [QueueBinding, PlacedBinding]);

        // Assert
        found.ShouldBe([otherKey]);
    }
}
