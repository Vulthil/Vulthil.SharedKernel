using System.Text;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.DeadLetters;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqDeadLetterTests : BaseUnitTestCase
{
    [Fact]
    public void TheNewestDeathNamesTheQueueTheExchangeAndTheMessagesOwnRoutingKey()
    {
        // Arrange
        var message = NewMessage(new Dictionary<string, object?>
        {
            [RabbitMqConstants.DeathHeader] = new List<object?>
            {
                Death("orders", "OrderCreated", "order.created", "copy.key"),
                Death("orders.Retry", "orders.Retry", "older.key"),
            },
            [RabbitMqConstants.DeliveryCountHeader] = 3L,
        });

        // Act
        var deadLetter = RabbitMqDeadLetter.Read(message);

        // Assert
        deadLetter.ShouldBe(new RabbitMqDeadLetter(message, "orders", "OrderCreated", "order.created", ReturnCount: 3));
    }

    [Theory]
    [MemberData(nameof(UnreadableDeaths))]
    public void AMessageWithoutAReadableDeathHasNoQueueAndKeepsItsRoutingKey(object? death)
    {
        // Arrange
        var message = NewMessage(new Dictionary<string, object?> { [RabbitMqConstants.DeathHeader] = death });

        // Act
        var deadLetter = RabbitMqDeadLetter.Read(message);

        // Assert
        deadLetter.ShouldBe(new RabbitMqDeadLetter(message, QueueName: null, Exchange: null, "message.key", ReturnCount: 0));
    }

    [Fact]
    public void AMessageWithoutHeadersHasNoQueue()
    {
        // Act
        var deadLetter = RabbitMqDeadLetter.Read(NewMessage(headers: null));

        // Assert
        deadLetter.QueueName.ShouldBeNull();
        deadLetter.ReturnCount.ShouldBe(0);
    }

    public static TheoryData<object?> UnreadableDeaths() => new((object?)null, "text", new List<object?>(), new List<object?> { "text" });

    private static Dictionary<string, object?> Death(string queue, string exchange, params string[] routingKeys) => new()
    {
        ["queue"] = Encoding.UTF8.GetBytes(queue),
        ["exchange"] = Encoding.UTF8.GetBytes(exchange),
        ["routing-keys"] = routingKeys.Select(object? (key) => Encoding.UTF8.GetBytes(key)).ToList(),
    };

    private static BasicGetResult NewMessage(Dictionary<string, object?>? headers) =>
        new(1, redelivered: false, "orders.Error", "message.key", messageCount: 0, new BasicProperties { Headers = headers }, "{}"u8.ToArray());
}
