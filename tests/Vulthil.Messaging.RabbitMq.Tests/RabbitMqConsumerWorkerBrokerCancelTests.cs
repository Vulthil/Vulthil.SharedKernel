using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerWorkerBrokerCancelTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const string ConsumerTag = "consumer-tag";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly TimerAwareFakeTimeProvider _timeProvider = new();
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly TaskCompletionSource _consumedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mock<IChannel> _channel;

    private IAsyncBasicConsumer? _capturedConsumer;
    private int _consumeCount;
    private int _failedDeclaresLeft;

    public RabbitMqConsumerWorkerBrokerCancelTests()
    {
        Use<IEnumerable<IConsumeFilter<OrderMessage>>>([]);
        Use(new OrderConsumer());
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<ILogger<RabbitMqConsumerWorker>>(NullLogger<RabbitMqConsumerWorker>.Instance);
        Use<TimeProvider>(_timeProvider);
        Use(_queue);
        Use(0);
        Use(ConsumerTag);
        Use<Func<CancellationToken, Task>>(DeclareQueueAsync);

        _channel = GetMock<IChannel>();
        _channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string consumerTag, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
            {
                _capturedConsumer = consumer;
                _calls.Enqueue($"consume {consumerTag}");
                if (Interlocked.Increment(ref _consumeCount) == 2)
                {
                    _consumedAgain.TrySetResult();
                }
            })
            .ReturnsAsync(ConsumerTag);
        _channel
            .Setup(c => c.BasicCancelAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string consumerTag, bool _, CancellationToken _) => _calls.Enqueue($"cancel {consumerTag}"))
            .Returns(Task.CompletedTask);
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
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task AFailedDeclareIsTriedAgainAfterTheBackoff()
    {
        // Arrange
        _failedDeclaresLeft = 1;
        var worker = await StartWorkerAsync();

        // Act
        await BrokerCancelsTheConsumerAsync();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);
        var consumedBeforeTheBackoff = _consumedAgain.Task.IsCompleted;
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await _consumedAgain.Task.WaitAsync(Patience, CancellationToken);
        await worker.StopAsync(CancellationToken);

        // Assert
        consumedBeforeTheBackoff.ShouldBeFalse();
        Calls.ShouldBe([$"consume {ConsumerTag}", "declare failed", "declare", $"consume {ConsumerTag}", $"cancel {ConsumerTag}", "close"]);
    }

    [Fact]
    public async Task AStopDuringTheBackoffEndsTheResumeAndDoesNotCancelTheCanceledConsumerAgain()
    {
        // Arrange
        _failedDeclaresLeft = int.MaxValue;
        var worker = await StartWorkerAsync();
        await BrokerCancelsTheConsumerAsync();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);

        // Act
        await worker.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        Calls.ShouldBe([$"consume {ConsumerTag}", "declare failed", "close"]);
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
}
