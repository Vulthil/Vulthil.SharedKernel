using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.RabbitMq.DeadLetters;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

/// <summary>
/// Runs the replayer against a channel that serves a dead-letter queue from memory and records what the replayer does to
/// it, in order.
/// </summary>
public sealed class RabbitMqDeadLetterReplayerTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const string OtherQueue = "invoices";
    private const string DeadLetterQueue = "shared.Error";

    private readonly Mock<IChannel> _channelMock;
    private readonly Queue<BasicGetResult> _deadLetters = new();
    private readonly List<string> _operations = [];
    private ulong _lastDeliveryTag;

    private readonly Lazy<RabbitMqDeadLetterReplayer> _lazyTarget;
    private RabbitMqDeadLetterReplayer Target => _lazyTarget.Value;

    public RabbitMqDeadLetterReplayerTests()
    {
        _channelMock = GetMock<IChannel>();
        _channelMock.SetupGet(channel => channel.IsOpen).Returns(true);
        _channelMock
            .Setup(channel => channel.MessageCountAsync(DeadLetterQueue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (uint)_deadLetters.Count);
        _channelMock
            .Setup(channel => channel.BasicGetAsync(DeadLetterQueue, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _deadLetters.TryDequeue(out var message) ? message : null);
        _channelMock
            .Setup(channel => channel.BasicPublishAsync(It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((string exchange, string routingKey, bool _, BasicProperties _, ReadOnlyMemory<byte> body, CancellationToken _) =>
            {
                _operations.Add($"publish {Encoding.UTF8.GetString(body.Span)} to '{exchange}' with '{routingKey}'");
                return ValueTask.CompletedTask;
            });
        _channelMock
            .Setup(channel => channel.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()))
            .Returns((ulong deliveryTag, bool _, CancellationToken _) =>
            {
                _operations.Add($"ack {deliveryTag}");
                return ValueTask.CompletedTask;
            });
        _channelMock
            .Setup(channel => channel.BasicNackAsync(0, true, true, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _operations.Add("return the rest");
                return ValueTask.CompletedTask;
            });
        GetMock<IConnection>()
            .Setup(connection => connection.CreateChannelAsync(It.Is<CreateChannelOptions>(options => options.PublisherConfirmationsEnabled && options.PublisherConfirmationTrackingEnabled), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_channelMock.Object);
        Use(TestProviders.Build(messaging =>
        {
            messaging.ConfigureQueue(QueueName, queue => queue.UseDeadLetterQueue(DeadLetterQueue));
            messaging.ConfigureQueue("no-dead-letters", _ => { });
        }));

        _lazyTarget = new(CreateInstance<RabbitMqDeadLetterReplayer>);
    }

    [Fact]
    public async Task EachMessageIsAcknowledgedOnlyAfterItWasPublishedToTheQueuesOwnExchangeWithItsRoutingKey()
    {
        // Arrange
        AddDeadLetter("m1", QueueName);
        AddDeadLetter("m2", QueueName);

        // Act
        var replayed = await Target.ReplayAsync(QueueName, cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(2);
        _operations.ShouldBe(
        [
            "publish m1 to 'orders' with 'order.created'",
            "ack 1",
            "publish m2 to 'orders' with 'order.created'",
            "ack 2",
        ]);
    }

    [Fact]
    public async Task AReplayStopsAfterTheMessagesThatWereThereWhenItStartedAlsoWhenEachOneComesBack()
    {
        // Arrange
        AddDeadLetter("m1", QueueName);
        AddDeadLetter("m2", QueueName);
        _channelMock
            .Setup(channel => channel.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                AddDeadLetter("again", QueueName);
                return ValueTask.CompletedTask;
            });

        // Act
        var replayed = await Target.ReplayAsync(QueueName, cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(2);
        _deadLetters.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AReplayStopsAtTheMaximumAndLeavesTheRestUntouched()
    {
        // Arrange
        AddDeadLetter("m1", QueueName);
        AddDeadLetter("m2", QueueName);
        AddDeadLetter("m3", QueueName);

        // Act
        var replayed = await Target.ReplayAsync(QueueName, maximum: 2, CancellationToken);

        // Assert
        replayed.ShouldBe(2);
        _deadLetters.Count.ShouldBe(1);
    }

    [Fact]
    public async Task MessagesOfAnotherQueueAreHeldAndReturnedTogetherAtTheEndAndDoNotCountTowardTheMaximum()
    {
        // Arrange
        AddDeadLetter("other1", OtherQueue);
        AddDeadLetter("other2", OtherQueue);
        AddDeadLetter("m1", QueueName);

        // Act
        var replayed = await Target.ReplayAsync(QueueName, maximum: 1, CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        _operations.ShouldBe(["publish m1 to 'orders' with 'order.created'", "ack 3", "return the rest"]);
    }

    [Fact]
    public async Task AMessageWithoutADeathHeaderStaysInTheDeadLetterQueue()
    {
        // Arrange
        _deadLetters.Enqueue(NewMessage("unknown", new BasicProperties()));

        // Act
        var replayed = await Target.ReplayAsync(QueueName, cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(0);
        _operations.ShouldBe(["return the rest"]);
    }

    [Fact]
    public async Task AMessageOfAnotherQueueThatWasReturnedOftenIsReplacedByACopySoTheDeliveryLimitNeverDropsIt()
    {
        // Arrange
        AddDeadLetter("other", OtherQueue, returnCount: 2);

        // Act
        var replayed = await Target.ReplayAsync(QueueName, cancellationToken: CancellationToken);

        // Assert
        replayed.ShouldBe(0);
        _operations.ShouldBe(["publish other to '' with 'shared.Error'", "ack 1"]);
    }

    [Fact]
    public async Task AFailedPublishLeavesTheMessageInTheDeadLetterQueue()
    {
        // Arrange
        AddDeadLetter("m1", QueueName);
        _channelMock
            .Setup(channel => channel.BasicPublishAsync(QueueName, It.IsAny<string>(), true, It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Throws(new PublishException(1, isReturn: true));

        // Act
        await Should.ThrowAsync<PublishException>(() => Target.ReplayAsync(QueueName, cancellationToken: CancellationToken));

        // Assert
        _operations.ShouldBe(["return the rest"]);
    }

    [Fact]
    public async Task AMissingQueueExchangeIsFoundBeforeAMessageIsTaken()
    {
        // Arrange
        AddDeadLetter("m1", QueueName);
        _channelMock
            .Setup(channel => channel.ExchangeDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no exchange 'orders'")));

        // Act
        await Should.ThrowAsync<OperationInterruptedException>(() => Target.ReplayAsync(QueueName, cancellationToken: CancellationToken));

        // Assert
        _deadLetters.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData(DeadLetterQueue)]
    public async Task AQueueThatThisApplicationDoesNotConsumeGivesAClearError(string queueName)
    {
        // Act
        var exception = await Should.ThrowAsync<ArgumentException>(() => Target.ReplayAsync(queueName, cancellationToken: CancellationToken));

        // Assert
        exception.ParamName.ShouldBe("queueName");
        exception.Message.ShouldContain($"'{queueName}'");
    }

    [Fact]
    public async Task AQueueWithoutADeadLetterQueueGivesAClearError()
    {
        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Target.ReplayAsync("no-dead-letters", cancellationToken: CancellationToken));

        // Assert
        exception.Message.ShouldContain("'no-dead-letters' has no dead-letter queue");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AMaximumOfZeroOrLessGivesAClearError(int maximum)
    {
        // Act
        var exception = await Should.ThrowAsync<ArgumentOutOfRangeException>(() => Target.ReplayAsync(QueueName, maximum, CancellationToken));

        // Assert
        exception.ParamName.ShouldBe("maximum");
    }

    private void AddDeadLetter(string body, string queueName, long? returnCount = null)
    {
        var headers = new Dictionary<string, object?>
        {
            [RabbitMqConstants.DeathHeader] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["queue"] = Encoding.UTF8.GetBytes(queueName),
                    ["exchange"] = "OrderCreated"u8.ToArray(),
                    ["routing-keys"] = new List<object?> { "order.created"u8.ToArray() },
                },
            },
        };
        if (returnCount is { } count)
        {
            headers[RabbitMqConstants.DeliveryCountHeader] = count;
        }

        _deadLetters.Enqueue(NewMessage(body, new BasicProperties { Headers = headers }));
    }

    private BasicGetResult NewMessage(string body, BasicProperties properties) =>
        new(++_lastDeliveryTag, redelivered: false, "orders.Error", "order.created", messageCount: 0, properties, Encoding.UTF8.GetBytes(body));
}
