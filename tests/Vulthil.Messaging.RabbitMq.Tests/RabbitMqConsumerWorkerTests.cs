using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerWorkerTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const string ReplyQueue = "reply.queue";
    private const string RequestCorrelationId = "corr-1";
    private const string UnparsableAddress = "//[";
    private const int ConsumerFailedEventId = 2202;
    private const int UnprocessableDeliveryEventId = 1103;
    private const int NoExecutionPlanEventId = 1101;
    private const int DeliveredBeforeDeliveryTimeEventId = 1115;

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly Mock<IChannel> _channel;
    private readonly List<CapturedPublish> _publishes = [];

    private IAsyncBasicConsumer? _capturedConsumer;

    public RabbitMqConsumerWorkerTests()
    {
        Use(TestProviders.Build());
        Use<IEnumerable<IConsumeFilter<TestMessage>>>([]);
        Use<IEnumerable<IConsumeFilter<TestRequest>>>([]);
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<ILogger<RabbitMqConsumerWorker>>(NullLogger<RabbitMqConsumerWorker>.Instance);
        Use<TimeProvider>(_timeProvider);
        Use(new RabbitMqConsumerChannelStatus());
        Use(0);
        Use("consumer-tag");

        _channel = GetMock<IChannel>();
        _channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string _, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
                _capturedConsumer = consumer)
            .ReturnsAsync("consumer-tag");
        _channel
            .Setup(c => c.BasicPublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback((string exchange, string routingKey, bool _, BasicProperties props, ReadOnlyMemory<byte> body, CancellationToken _) =>
                _publishes.Add(new CapturedPublish(exchange, routingKey, props, body.ToArray())))
            .Returns(ValueTask.CompletedTask);
    }

    [Fact]
    public async Task ProcessAsyncLeavesTheDeliveryUnsettledWhenCancelledDuringShutdown()
    {
        // Arrange
        Use(new CancellingConsumer());
        await StartWorkerAsync(QueueConsuming<CancellingConsumer, TestMessage>());
        using var cancelledSource = new CancellationTokenSource();
        await cancelledSource.CancelAsync();

        // Act
        await DeliverAsync(new TestMessage("payload"), cancelledSource.Token);

        // Assert
        VerifyUnsettled();
        _publishes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARequestConsumerStoppedByShutdownSendsNoReplyAndLeavesTheDeliveryUnsettled()
    {
        // Arrange
        Use(new CancellingRequestConsumer());
        await StartWorkerAsync(QueueAnswering<CancellingRequestConsumer>());
        using var cancelledSource = new CancellationTokenSource();
        await cancelledSource.CancelAsync();

        // Act
        await DeliverAsync(new TestRequest("query"), cancelledSource.Token, ReplyQueue, RequestCorrelationId);

        // Assert
        VerifyUnsettled();
        _publishes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARequestConsumersReplyGoesToItsReplyToQueueThroughTheDefaultExchangeUnderTheRequestsCorrelationId()
    {
        // Arrange
        Use(new EchoRequestConsumer());
        await StartWorkerAsync(QueueAnswering<EchoRequestConsumer>());

        // Act
        await DeliverAsync(new TestRequest("Find users"), CancellationToken, ReplyQueue, RequestCorrelationId);

        // Assert
        var reply = _publishes.ShouldHaveSingleItem();
        reply.Exchange.ShouldBe(string.Empty);
        reply.RoutingKey.ShouldBe(ReplyQueue);
        reply.Properties.CorrelationId.ShouldBe(RequestCorrelationId);
        var envelope = JsonSerializer.Deserialize<MessageEnvelope>(reply.Body).ShouldNotBeNull();
        envelope.RequestId.ShouldBe(RequestCorrelationId);
        envelope.Message.Deserialize<TestResponse>().ShouldNotBeNull().Result.ShouldBe("Processed: Find users");
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AConsumerFailureIsLoggedWithTheQueueTheRoutingKeyAndTheMessageTypeInItsScope()
    {
        // Arrange
        using var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), loggerFactory.CreateLogger<DeliveryDispatcher>()));
        Use(loggerFactory.CreateLogger<RabbitMqConsumerWorker>());
        Use(new ThrowingConsumer());
        await StartWorkerAsync(QueueConsuming<ThrowingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken);

        // Assert
        var failure = logs.Entries.Where(entry => entry.EventId == ConsumerFailedEventId).ShouldHaveSingleItem();
        failure.Scope["Queue"].ShouldBe(QueueName);
        failure.Scope["RoutingKey"].ShouldBe(QueueName);
        failure.Scope["MessageType"].ShouldBe(typeof(TestMessage).FullName);
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData("not a number", 0)]
    public async Task ADeliveryWithATextRetryCountRunsItsConsumerAtTheRoundTheTextNamesAndIsAcked(string retryCount, int expectedRound)
    {
        // Arrange
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken, headers: TextHeader(RabbitMqConstants.RetryCountHeader, retryCount));

        // Assert
        consumer.Round.ShouldBe(expectedRound);
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheReceiveSpanOfADeliveryWithATextRetryCountCarriesTheRoundTheTextNames()
    {
        // Arrange
        var messageId = Guid.NewGuid().ToString();
        Activity? receiveSpan = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RabbitMqTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(RabbitMqTelemetry.Tags.MessagingMessageId), messageId))
                {
                    receiveSpan = activity;
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        Use(new RoundRecordingConsumer());
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken, headers: TextHeader(RabbitMqConstants.RetryCountHeader, "2"), messageId: messageId);

        // Assert
        receiveSpan.ShouldNotBeNull().GetTagItem(RabbitMqTelemetry.Tags.RetryCount).ShouldBe(2);
    }

    [Fact]
    public async Task ADeliveryWithAnAddressTheWorkerCannotParseIsNackedAndLoggedWithoutRunningItsConsumer()
    {
        // Arrange
        using var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        Use(loggerFactory.CreateLogger<RabbitMqConsumerWorker>());
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken, headers: TextHeader(MessageHeaders.FaultAddress, UnparsableAddress));

        // Assert
        consumer.Round.ShouldBeNull();
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>()), Times.Once);
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        logs.Entries.ShouldContain(entry => entry.EventId == UnprocessableDeliveryEventId);
    }

    [Fact]
    public async Task ADeliveryWithAnAddressTheWorkerCannotParseIsLeftUnsettledDuringShutdown()
    {
        // Arrange
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());
        using var cancelledSource = new CancellationTokenSource();
        await cancelledSource.CancelAsync();

        // Act
        await Should.ThrowAsync<UriFormatException>(
            () => DeliverAsync(new TestMessage("payload"), cancelledSource.Token, headers: TextHeader(MessageHeaders.FaultAddress, UnparsableAddress)));

        // Assert
        consumer.Round.ShouldBeNull();
        VerifyUnsettled();
    }

    [Fact]
    public async Task ADeliveryWhosePartitionKeyCannotBeReadIsNackedWithoutRunningItsConsumer()
    {
        // Arrange
        Use(TestProviders.Build(messaging => messaging.UsePartitioner<TestMessage>(2, context => context.Message.Value)));
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken, headers: TextHeader(MessageHeaders.FaultAddress, UnparsableAddress));

        // Assert
        consumer.Round.ShouldBeNull();
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>()), Times.Once);
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADeliveryOfAMessageTypeTheQueueHasNoPlanForIsNackedWithoutRequeueAndLogged()
    {
        // Arrange
        using var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        Use(loggerFactory.CreateLogger<RabbitMqConsumerWorker>());
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new UnplannedMessage("payload"), CancellationToken);

        // Assert
        consumer.Round.ShouldBeNull();
        VerifyNackedWithoutRequeue();
        logs.Entries.ShouldContain(entry => entry.EventId == NoExecutionPlanEventId);
    }

    [Fact]
    public async Task AnEnvelopeOfAMessageTypeTheQueueHasNoPlanForIsNackedWithoutRequeue()
    {
        // Arrange
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());
        var envelope = new MessageEnvelope
        {
            MessageType = new Uri("urn:message:Acme.Orders:OrderCancelled"),
            Message = JsonSerializer.SerializeToElement(new UnplannedMessage("payload")),
        };

        // Act
        await DeliverAsync(envelope, CancellationToken);

        // Assert
        consumer.Round.ShouldBeNull();
        VerifyNackedWithoutRequeue();
    }

    [Fact]
    public async Task ADeliveryOfAMessageTypeAPartitionedQueueHasNoPlanForIsNackedWithoutRequeue()
    {
        // Arrange
        Use(TestProviders.Build(messaging => messaging.UsePartitioner<TestMessage>(2, context => context.Message.Value)));
        var consumer = new RoundRecordingConsumer();
        Use(consumer);
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new UnplannedMessage("payload"), CancellationToken);

        // Assert
        consumer.Round.ShouldBeNull();
        VerifyNackedWithoutRequeue();
    }

    [Fact]
    public async Task DeliveriesThatComeBeforeTheirDeliveryTimeAreProcessedAndLogOneWarning()
    {
        // Arrange
        using var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        Use(loggerFactory.CreateLogger<RabbitMqConsumerWorker>());
        Use(new RoundRecordingConsumer());
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("first"), CancellationToken, headers: DeliveryTimeIn(TimeSpan.FromMinutes(1)));
        await DeliverAsync(new TestMessage("second"), CancellationToken, headers: DeliveryTimeIn(TimeSpan.FromMinutes(1)));

        // Assert
        logs.Entries.Count(entry => entry.EventId == DeliveredBeforeDeliveryTimeEventId).ShouldBe(1);
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task ADeliveryAtItsDeliveryTimeLogsNoWarningAlsoWhenTheClockOfTheConsumerIsALittleBehind(int secondsUntilDeliveryTime)
    {
        // Arrange
        using var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        Use(loggerFactory.CreateLogger<RabbitMqConsumerWorker>());
        Use(new RoundRecordingConsumer());
        await StartWorkerAsync(QueueConsuming<RoundRecordingConsumer, TestMessage>());

        // Act
        await DeliverAsync(new TestMessage("payload"), CancellationToken, headers: DeliveryTimeIn(TimeSpan.FromSeconds(secondsUntilDeliveryTime)));

        // Assert
        logs.Entries.ShouldNotContain(entry => entry.EventId == DeliveredBeforeDeliveryTimeEventId);
    }

    private Dictionary<string, object?> DeliveryTimeIn(TimeSpan delay)
        => new() { [MessageHeaders.DeliveryTime] = (_timeProvider.GetUtcNow() + delay).ToUnixTimeMilliseconds() };

    private static QueueDefinition QueueConsuming<TConsumer, TMessage>()
        where TConsumer : class, IConsumer<TMessage>
        where TMessage : notnull
    {
        var queue = new QueueDefinition(QueueName);
        queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(TConsumer)),
            MessageType = new MessageType(typeof(TMessage)),
        });
        return queue;
    }

    private static QueueDefinition QueueAnswering<TConsumer>()
        where TConsumer : class, IRequestConsumer<TestRequest, TestResponse>
    {
        var queue = new QueueDefinition(QueueName);
        queue.AddConsumer(new RequestConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(TConsumer)),
            MessageType = new MessageType(typeof(TestRequest)),
            ResponseType = typeof(TestResponse),
        });
        return queue;
    }

    private async Task StartWorkerAsync(QueueDefinition queue)
    {
        Use(queue);
        Use(CreateInstance<QueueDispatchPlans>());

        var worker = CreateInstance<RabbitMqConsumerWorker>();
        await worker.StartAsync(CancellationToken);
        _capturedConsumer.ShouldNotBeNull();
    }

    private Task DeliverAsync<TMessage>(
        TMessage message,
        CancellationToken cancellationToken,
        string? replyTo = null,
        string? correlationId = null,
        IDictionary<string, object?>? headers = null,
        string? messageId = null)
        where TMessage : notnull
        => _capturedConsumer!.HandleBasicDeliverAsync(
            "consumer-tag",
            1,
            false,
            QueueName,
            QueueName,
            new BasicProperties
            {
                Type = typeof(TMessage).FullName,
                MessageId = messageId,
                ReplyTo = replyTo,
                CorrelationId = correlationId,
                Headers = headers ?? new Dictionary<string, object?>(),
            },
            JsonSerializer.SerializeToUtf8Bytes(message),
            cancellationToken);

    private static Dictionary<string, object?> TextHeader(string key, string value)
        => new() { [key] = Encoding.UTF8.GetBytes(value) };

    private void VerifyNackedWithoutRequeue()
    {
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>()), Times.Once);
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void VerifyUnsettled()
    {
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed record CapturedPublish(string Exchange, string RoutingKey, BasicProperties Properties, byte[] Body);

    private sealed record TestMessage(string Value);

    private sealed record UnplannedMessage(string Value);

    internal sealed record TestRequest(string Query);

    internal sealed record TestResponse(string Result);

    private sealed class CancellingConsumer : IConsumer<TestMessage>
    {
        public Task ConsumeAsync(IMessageContext<TestMessage> messageContext, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException();
    }

    private sealed class ThrowingConsumer : IConsumer<TestMessage>
    {
        public Task ConsumeAsync(IMessageContext<TestMessage> messageContext, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("consumer exploded");
    }

    private sealed class RoundRecordingConsumer : IConsumer<TestMessage>
    {
        public int? Round { get; private set; }

        public Task ConsumeAsync(IMessageContext<TestMessage> messageContext, CancellationToken cancellationToken = default)
        {
            Round = messageContext.RetryCount;
            return Task.CompletedTask;
        }
    }

    private sealed class CancellingRequestConsumer : IRequestConsumer<TestRequest, TestResponse>
    {
        public Task<TestResponse> ConsumeAsync(IMessageContext<TestRequest> messageContext, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException(cancellationToken);
    }

    private sealed class EchoRequestConsumer : IRequestConsumer<TestRequest, TestResponse>
    {
        public Task<TestResponse> ConsumeAsync(IMessageContext<TestRequest> messageContext, CancellationToken cancellationToken = default)
            => Task.FromResult(new TestResponse($"Processed: {messageContext.Message.Query}"));
    }

    private sealed record CapturedLog(int EventId, IReadOnlyDictionary<string, object?> Scope);

    /// <summary>
    /// Captures each entry with the values of every scope open when it was logged, read from the logger factory's
    /// shared scope provider, so a test sees scopes opened on one logger in entries written by another.
    /// </summary>
    private sealed class ScopeCapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
    {
        private readonly List<CapturedLog> _entries = [];
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public IReadOnlyList<CapturedLog> Entries => _entries;

        public ILogger CreateLogger(string categoryName) => new ScopeCapturingLogger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose()
        {
        }

        private sealed class ScopeCapturingLogger(ScopeCapturingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => provider._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var scope = new Dictionary<string, object?>();
                provider._scopes.ForEachScope(static (scopeState, values) =>
                {
                    if (scopeState is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var (key, value) in pairs)
                        {
                            values[key] = value;
                        }
                    }
                }, scope);
                provider._entries.Add(new CapturedLog(eventId.Id, scope));
            }
        }
    }
}
