using System.Collections.Concurrent;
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

public sealed class RabbitMqConsumerWorkerBrokerCancelTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const string ConsumerTag = "consumer-tag";
    private const int ConsumerResumedEventId = 1112;
    private const int ConsumerResumeFailedEventId = 1113;
    private const int ConsumerChannelClosedEventId = 1114;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly ShutdownEventArgs QueueNotFound = new(ShutdownInitiator.Peer, 404, "NOT_FOUND - no queue 'orders'");

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly TimerAwareFakeTimeProvider _timeProvider = new();
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly TaskCompletionSource _consumedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CapturingLogger _logger = new();
    private readonly RabbitMqConsumerChannelStatus _channelStatus = new();
    private readonly Mock<IChannel> _channel;
    private readonly Mock<IRecoverable> _recoverableChannel;

    private IAsyncBasicConsumer? _capturedConsumer;
    private int _consumeCount;
    private int _failedDeclaresLeft;
    private int _consumesThatCloseTheChannelLeft;
    private bool _secondConsumeIsFollowedByAClose;
    private bool _cancelFails;
    private volatile bool _channelOpen = true;

    public RabbitMqConsumerWorkerBrokerCancelTests()
    {
        Use<IEnumerable<IConsumeFilter<OrderMessage>>>([]);
        Use(new OrderConsumer());
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<ILogger<RabbitMqConsumerWorker>>(_logger);
        Use<TimeProvider>(_timeProvider);
        Use(_channelStatus);
        Use(_queue);
        Use(0);
        Use(ConsumerTag);
        Use<Func<CancellationToken, Task>>(DeclareQueueAsync);

        GetMock<IConnection>().SetupGet(c => c.IsOpen).Returns(true);

        _channel = GetMock<IChannel>();
        _recoverableChannel = _channel.As<IRecoverable>();
        _channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Returns((string _, bool _, string consumerTag, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
                ConsumeAsync(consumerTag, consumer));
        _channel.SetupGet(c => c.IsOpen).Returns(() => _channelOpen);
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string consumerTag, bool _, CancellationToken _) => CancelAsync(consumerTag));
        _channel
            .Setup(c => c.DisposeAsync())
            .Callback(() => _calls.Enqueue("close"))
            .Returns(ValueTask.CompletedTask);
    }

    private IReadOnlyList<string> Calls => [.. _calls];

    [Fact]
    public async Task ABrokerCancelDeclaresTheQueueAgainAndConsumesAgainWithTheSameConsumerTag()
    {
        // Arrange
        var worker = await StartWorkerAsync();

        // Act
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", $"cancel {ConsumerTag}", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task AQueueThatTheBrokerCanStillBeDeletingIsNotDeclaredAndNotConsumedYet()
    {
        // Arrange
        var worker = await StartWorkerAsync();

        // Act
        await BrokerCancelsTheConsumerAsync();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(999));
        var callsBeforeTheWaitEnds = Calls;
        await worker.StopAsync(CancellationToken);

        // Assert
        callsBeforeTheWaitEnds.ShouldBe([$"consume {ConsumerTag}", $"cancel {ConsumerTag}"]);
    }

    [Fact]
    public async Task AFailedCancelOfTheCanceledConsumerDoesNotStopTheResume()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        _cancelFails = true;

        // Act
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        _cancelFails = false;
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", "cancel failed", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task AFailedDeclareIsTriedAgainAfterTheBackoff()
    {
        // Arrange
        _failedDeclaresLeft = 1;
        var worker = await StartWorkerAsync();

        // Act
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await _timeProvider.WaitForTimerAsync(2).WaitAsync(Patience, CancellationToken);
        var consumedBeforeTheBackoff = _consumedAgain.Task.IsCompleted;
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        consumedBeforeTheBackoff.ShouldBeFalse();
        Calls.ShouldBe([$"consume {ConsumerTag}", $"cancel {ConsumerTag}", "declare failed", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task AStopDuringTheBackoffEndsTheResumeAndDoesNotCancelTheCanceledConsumerAgain()
    {
        // Arrange
        _failedDeclaresLeft = int.MaxValue;
        var worker = await StartWorkerAsync();
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await _timeProvider.WaitForTimerAsync(2).WaitAsync(Patience, CancellationToken);

        // Act
        await worker.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", $"cancel {ConsumerTag}", "declare failed", "close"]);
    }

    [Fact]
    public async Task ABrokerCancelAfterTheStopBeganDoesNotDeclareTheQueueAgain()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        worker.BeginStop();

        // Act
        await BrokerCancelsTheConsumerAsync();
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task ACancelThatTheClientConfirmsDoesNotDeclareTheQueueAgain()
    {
        // Arrange
        var worker = await StartWorkerAsync();

        // Act
        await _capturedConsumer.ShouldNotBeNull().HandleBasicCancelOkAsync(ConsumerTag, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldNotContain("declare");
    }

    [Fact]
    public async Task AConsumeThatClosesTheChannelWaitsForTheChannelWithOneErrorAndConsumesAgainWhenItOpens()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        _consumesThatCloseTheChannelLeft = 1;
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await WaitForTheBackoffAndEndItAsync(2, TimeSpan.FromSeconds(2));
        await WaitForTheBackoffAndEndItAsync(3, TimeSpan.FromSeconds(4));
        await _timeProvider.WaitForTimerAsync(4).WaitAsync(Patience, CancellationToken);
        var closedWhileWaiting = _channelStatus.GetClosedChannels();

        // Act
        await OpenTheChannelAgainAsync();
        _timeProvider.Advance(TimeSpan.FromSeconds(8));
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", $"cancel {ConsumerTag}", "declare", "consume closed the channel", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
        _logger.Count(ConsumerChannelClosedEventId).ShouldBe(1);
        _logger.Count(ConsumerResumeFailedEventId).ShouldBe(0);
        closedWhileWaiting.ShouldBe([(QueueName, 0)]);
        _channelStatus.GetClosedChannels().ShouldBeEmpty();
    }

    [Fact]
    public async Task AResumeDoesNotTakeBackTheReportOfAChannelThatTheBrokerClosesRightAfterTheConsume()
    {
        // Arrange
        await StartWorkerAsync();
        _secondConsumeIsFollowedByAClose = true;

        // Act
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await _logger.WaitForAsync(ConsumerResumedEventId).WaitAsync(Patience, CancellationToken);

        // Assert
        _channelStatus.GetClosedChannels().ShouldBe([(QueueName, 0)]);
        _logger.Count(ConsumerChannelClosedEventId).ShouldBe(1);
    }

    [Fact]
    public async Task AStopWhileTheChannelIsClosedNoLongerReportsTheChannel()
    {
        // Arrange
        var worker = await StartWorkerAsync();
        _consumesThatCloseTheChannelLeft = 1;
        await BrokerCancelsTheConsumerAsync();
        await WaitForTheBackoffAndEndItAsync(1, TimeSpan.FromSeconds(1));
        await WaitForTheBackoffAndEndItAsync(2, TimeSpan.FromSeconds(2));
        await _timeProvider.WaitForTimerAsync(3).WaitAsync(Patience, CancellationToken);
        var closedWhileWaiting = _channelStatus.GetClosedChannels();

        // Act
        await worker.StopAsync(CancellationToken);

        // Assert
        closedWhileWaiting.ShouldBe([(QueueName, 0)]);
        _channelStatus.GetClosedChannels().ShouldBeEmpty();
    }

    private async Task<string> ConsumeAsync(string consumerTag, IAsyncBasicConsumer consumer)
    {
        if (Interlocked.Decrement(ref _consumesThatCloseTheChannelLeft) >= 0)
        {
            _calls.Enqueue("consume closed the channel");
            await BrokerClosesTheChannelAsync();
            throw new OperationInterruptedException(QueueNotFound);
        }

        _capturedConsumer = consumer;
        _calls.Enqueue($"consume {consumerTag}");
        if (Interlocked.Increment(ref _consumeCount) == 2)
        {
            _consumedAgain.TrySetResult();
            if (_secondConsumeIsFollowedByAClose)
            {
                await BrokerClosesTheChannelAsync();
            }
        }

        return ConsumerTag;
    }

    private Task BrokerClosesTheChannelAsync()
    {
        _channelOpen = false;
        return _channel.RaiseAsync(channel => channel.ChannelShutdownAsync += null, _channel.Object, QueueNotFound);
    }

    private Task OpenTheChannelAgainAsync()
    {
        _channelOpen = true;
        return _recoverableChannel.RaiseAsync(channel => channel.RecoveryAsync += null, _channel.Object, new AsyncEventArgs());
    }

    private Task CancelAsync(string consumerTag)
    {
        _calls.Enqueue(_cancelFails ? "cancel failed" : $"cancel {consumerTag}");
        return _cancelFails
            ? Task.FromException(new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 541, "INTERNAL_ERROR")))
            : Task.CompletedTask;
    }

    private Task DeclareQueueAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Decrement(ref _failedDeclaresLeft) >= 0)
        {
            _calls.Enqueue("declare failed");
            throw new InvalidOperationException("Simulated declare failure.");
        }

        _calls.Enqueue("declare");
        return Task.CompletedTask;
    }

    private async Task WaitForTheBackoffAndEndItAsync(int timer, TimeSpan delay)
    {
        await _timeProvider.WaitForTimerAsync(timer).WaitAsync(Patience, CancellationToken);
        _timeProvider.Advance(delay);
    }

    private Task BrokerCancelsTheConsumerAsync()
        => _capturedConsumer.ShouldNotBeNull().HandleBasicCancelAsync(ConsumerTag, CancellationToken);

    private async Task<RabbitMqConsumerWorker> StartWorkerAsync()
    {
        _queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(OrderConsumer)),
            MessageType = new MessageType(typeof(OrderMessage)),
        });
        Use(TestProviders.Build());
        Use(CreateInstance<QueueDispatchPlans>());

        var worker = CreateInstance<RabbitMqConsumerWorker>();
        await worker.StartAsync(CancellationToken);
        return worker;
    }

    public sealed record OrderMessage(string Id);

    public sealed class OrderConsumer : IConsumer<OrderMessage>
    {
        public Task ConsumeAsync(IMessageContext<OrderMessage> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingLogger : ILogger<RabbitMqConsumerWorker>
    {
        private readonly ConcurrentQueue<int> _eventIds = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _logged = new();

        public int Count(int eventId) => _eventIds.Count(id => id == eventId);

        public Task WaitForAsync(int eventId) => Logged(eventId).Task;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _eventIds.Enqueue(eventId.Id);
            Logged(eventId.Id).TrySetResult();
        }

        private TaskCompletionSource Logged(int eventId) =>
            _logged.GetOrAdd(eventId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
