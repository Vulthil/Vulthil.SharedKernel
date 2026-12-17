using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqQueueDeclarationTests : BaseUnitTestCase
{
    private const string Queue = "orders";
    private const string DeadLetterQueue = "orders.Error";
    private const string RefusalReason = "PRECONDITION_FAILED - inequivalent arg 'x-queue-type' for queue 'orders'";

    private readonly CapturingLogger _logger = new();
    private readonly RabbitMqQueueTopology _topology;

    public RabbitMqQueueDeclarationTests()
    {
        var provider = TestProviders.Build(messaging => messaging.ConfigureQueue(Queue, queue => queue
            .ConfigureQueue(definition => definition.DeadLetter = new DeadLetterDefinition { Enabled = true })
            .AddConsumer<OrderPlacedConsumer>()));
        var definition = provider.QueueDefinitions.Single();
        _topology = RabbitMqQueueTopology.Create(definition, provider, new QueueDispatchPlans(provider, definition));

        GetMock<IConnection>()
            .Setup(connection => connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GetMock<IChannel>().Object);
    }

    private static OperationInterruptedException Refusal(ushort replyCode) =>
        new(new ShutdownEventArgs(ShutdownInitiator.Peer, replyCode, RefusalReason));

    private void RefuseQueueDeclare(ushort replyCode, string queue = Queue) =>
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Refusal(replyCode));

    private void RefuseExchangeDeclare(string exchange = Queue) =>
        GetMock<IChannel>()
            .Setup(channel => channel.ExchangeDeclareAsync(exchange, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Refusal(406));

    private Task DeclareAsync(bool consumeChangedAsIs) =>
        RabbitMqQueueDeclaration.DeclareAsync(GetMock<IConnection>().Object, _topology, consumeChangedAsIs, _logger, CancellationToken);

    private void VerifyQueueBound(Times times) =>
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            times);

    [Fact]
    public async Task AQueueWithOtherSettingsIsConsumedAsItIsOnANewChannel()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        _topology.Drift.QueueDiffers.ShouldBeTrue();
        _topology.Drift.ExchangeDiffers.ShouldBeFalse();
        GetMock<IConnection>().Verify(
            connection => connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        VerifyQueueBound(Times.Once());
    }

    [Fact]
    public async Task AnExchangeWithOtherSettingsIsUsedAsItIs()
    {
        // Arrange
        RefuseExchangeDeclare();

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        _topology.Drift.ExchangeDiffers.ShouldBeTrue();
        _topology.Drift.QueueDiffers.ShouldBeFalse();
        VerifyQueueBound(Times.Once());
    }

    [Fact]
    public async Task AQueueWithOtherSettingsIsRefusedWhenTheBusDoesNotRecreateChangedQueues()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        var exception = await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: false));

        // Assert
        exception.ShutdownReason!.ReplyCode.ShouldBe((ushort)406);
        _topology.Drift.QueueDiffers.ShouldBeFalse();
        VerifyQueueBound(Times.Never());
    }

    [Fact]
    public async Task ARefusalForAnotherReasonIsThrown()
    {
        // Arrange
        RefuseQueueDeclare(405);

        // Act
        var exception = await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: true));

        // Assert
        exception.ShutdownReason!.ReplyCode.ShouldBe((ushort)405);
        _topology.Drift.QueueDiffers.ShouldBeFalse();
    }

    public static TheoryData<string, int> RefusedEntities => new()
    {
        { "queue exchange", 1513 },
        { "queue", 1514 },
        { "dead-letter queue", 1515 },
        { "message exchange", 1516 },
    };

    [Theory]
    [MemberData(nameof(RefusedEntities))]
    public async Task ARefusedDeclareIsExplainedWithTheBrokersReason(string entity, int eventId)
    {
        // Arrange
        switch (entity)
        {
            case "queue exchange":
                RefuseExchangeDeclare();
                break;
            case "queue":
                RefuseQueueDeclare(406);
                break;
            case "dead-letter queue":
                RefuseQueueDeclare(406, DeadLetterQueue);
                break;
            case "message exchange":
                RefuseExchangeDeclare(typeof(OrderPlaced).FullName!);
                break;
        }

        // Act
        await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: false));

        // Assert
        var entry = _logger.Entries.ShouldHaveSingleItem();
        entry.Id.ShouldBe(eventId);
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Message.ShouldContain(RefusalReason);
        entry.Message.ShouldContain($"'{Queue}'");
    }

    [Fact]
    public async Task AQueueConsumedAsItIsIsNotExplainedAsAnError()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        _logger.Entries.ShouldNotContain(entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ARefusalForAnotherReasonIsNotExplained()
    {
        // Arrange
        RefuseQueueDeclare(405);

        // Act
        await Should.ThrowAsync<OperationInterruptedException>(() => DeclareAsync(consumeChangedAsIs: false));

        // Assert
        _logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task EveryChannelIsClosed()
    {
        // Arrange
        RefuseQueueDeclare(406);

        // Act
        await DeclareAsync(consumeChangedAsIs: true);

        // Assert
        GetMock<IChannel>().Verify(channel => channel.DisposeAsync(), Times.Exactly(2));
    }

    public sealed record OrderPlaced(int Id);

    public sealed class OrderPlacedConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed record LogEntry(int Id, LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(new LogEntry(eventId.Id, logLevel, formatter(state, exception)));
    }
}
