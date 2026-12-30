using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerWorkerUnreadableBodyTests : BaseUnitTestCase
{
    private const string QueueName = "orders";
    private const int PoisonMessageEventId = 1102;
    private const int UnprocessableDeliveryEventId = 1103;

    private readonly QueueDefinition _queue = new(QueueName);
    private readonly ReaderScript _reader = new();
    private readonly OrderConsumer _consumer = new();
    private readonly QuoteConsumer _quoteConsumer = new();
    private readonly Mock<IChannel> _channel;
    private readonly Mock<ILogger<RabbitMqConsumerWorker>> _logger;

    private IAsyncBasicConsumer? _capturedConsumer;

    public RabbitMqConsumerWorkerUnreadableBodyTests()
    {
        UseProvider();
        Use<IEnumerable<IConsumeFilter<Order>>>([]);
        Use<IEnumerable<IConsumeFilter<QuoteRequest>>>([]);
        Use(_consumer);
        Use(_quoteConsumer);
        Use(new DeliveryDispatcher(new AutoMockerServiceScopeFactory(AutoMocker), NullLogger<DeliveryDispatcher>.Instance));
        Use<TimeProvider>(new FakeTimeProvider());
        Use(new RabbitMqConsumerChannelStatus());
        Use(_queue);
        Use(0);
        Use("consumer-tag");

        _logger = GetMock<ILogger<RabbitMqConsumerWorker>>();
        _logger.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        _channel = GetMock<IChannel>();
        _channel
            .Setup(c => c.BasicConsumeAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IDictionary<string, object?>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, string _, bool _, bool _, IDictionary<string, object?> _, IAsyncBasicConsumer consumer, CancellationToken _) =>
                _capturedConsumer = consumer)
            .ReturnsAsync("consumer-tag");
    }

    public static TheoryData<Exception, bool> WhatAReadCanThrow()
    {
        var data = new TheoryData<Exception, bool>();
        foreach (var inEnvelope in new[] { true, false })
        {
            data.Add(new JsonException("json"), inEnvelope);
            data.Add(new NotSupportedException("not supported"), inEnvelope);
            data.Add(new ArgumentException("a rule of the message"), inEnvelope);
            data.Add(new FormatException("format"), inEnvelope);
            data.Add(new OperationCanceledException("canceled"), inEnvelope);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(WhatAReadCanThrow), DisableDiscoveryEnumeration = true)]
    public async Task ADeliveryWhoseBodyCannotBeReadIsNackedWithoutRequeueAndLoggedWithTheException(Exception failure, bool inEnvelope)
    {
        // Arrange
        _reader.Failure = failure;
        await StartWorkerAsync(ConsumeOrders);

        // Act
        await DeliverAsync(inEnvelope ? Envelope("urn:message:order", "A-1") : "\"A-1\"", "urn:message:order");

        // Assert
        VerifyRejected();
        VerifyLogged(PoisonMessageEventId, failure.GetType());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ADeliveryWhoseBodyCannotBeReadIsNackedOnEveryKindOfQueue(bool partitioned, bool singleActiveConsumer)
    {
        // Arrange
        UseProvider(messaging =>
        {
            if (partitioned)
            {
                messaging.UsePartitioner<Order>(2, context => context.Message.OrderId);
            }
        });
        _queue.SingleActiveConsumer = singleActiveConsumer;
        _reader.Failure = new ArgumentException("a rule of the message");
        await StartWorkerAsync(ConsumeOrders);

        // Act
        await DeliverAsync(Envelope("urn:message:order", "A-1"), "urn:message:order");

        // Assert
        VerifyRejected();
    }

    [Fact]
    public async Task ARequestWhoseBodyCannotBeReadIsNackedAndGetsNoReply()
    {
        // Arrange
        _reader.Failure = new ArgumentException("a rule of the message");
        await StartWorkerAsync(AnswerQuotes);

        // Act
        await DeliverAsync(Envelope("urn:message:quote", "sku-1"), "urn:message:quote", replyTo: "reply.queue");

        // Assert
        VerifyRejected();
        _channel.Verify(c => c.BasicPublishAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARetryCopyWhoseBodyCannotBeReadIsNacked()
    {
        // Arrange
        _reader.Failure = new ArgumentException("a rule of the message");
        await StartWorkerAsync(ConsumeOrders);

        // Act
        await DeliverAsync(
            Envelope("urn:message:order", "A-1"),
            "urn:message:order",
            new Dictionary<string, object?>
            {
                [RabbitMqConstants.RetryCountHeader] = 1,
                [RabbitMqConstants.RetryHandlersHeader] = RabbitMqConstants.SerializeRetryHandlerIdentities([typeof(OrderConsumer).FullName!]),
            });

        // Assert
        VerifyRejected();
    }

    [Theory]
    [MemberData(nameof(WhatAReadCanThrow), DisableDiscoveryEnumeration = true)]
    public async Task ADeliveryWhoseBodyCannotBeReadStaysUnsettledDuringShutdown(Exception failure, bool inEnvelope)
    {
        // Arrange
        _reader.Failure = failure;
        await StartWorkerAsync(ConsumeOrders);
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        // Act
        await Record.ExceptionAsync(
            () => DeliverAsync(inEnvelope ? Envelope("urn:message:order", "A-1") : "\"A-1\"", "urn:message:order", cancellationToken: shutdown.Token));

        // Assert
        _consumer.Consumed.ShouldBeEmpty();
        VerifySettled(acks: 0, nacks: 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEnvelopeWithAFieldThatCannotBeReadIsNackedAndNotReadAsTheMessage(bool converterThrows)
    {
        // Arrange
        UseProvider(messaging => messaging.ConfigureMessagingOptions(options =>
        {
            if (converterThrows)
            {
                options.JsonSerializerOptions.Converters.Add(new StrictDateConverter());
            }
        }));
        var consumer = new PlainOrderConsumer();
        Use(consumer);
        await StartWorkerAsync(ConsumePlainOrders);

        // Act
        await DeliverAsync(
            """{"messageType":"urn:message:plain-order","message":{"OrderId":"A-1"},"sentTime":"yesterday"}""",
            "urn:message:plain-order");

        // Assert
        consumer.Consumed.ShouldBeEmpty();
        VerifyRejected();
        VerifyLogged(PoisonMessageEventId, converterThrows ? typeof(FormatException) : typeof(JsonException));
    }

    [Theory]
    [InlineData("""{"OrderId":"A-1","sentTime":"yesterday"}""")]
    [InlineData("""{"OrderId":"A-1","messageType":"created","message":"hello"}""")]
    [InlineData("""{"OrderId":"A-1","messageType":"created","message":"hello","sentTime":"yesterday"}""")]
    public async Task ABareBodyThatOnlySharesFieldNamesWithTheEnvelopeIsReadAsTheMessage(string body)
    {
        // Arrange
        UseProvider(messaging => messaging.ConfigureMessagingOptions(options => options.JsonSerializerOptions.Converters.Add(new StrictDateConverter())));
        var consumer = new PlainOrderConsumer();
        Use(consumer);
        await StartWorkerAsync(ConsumePlainOrders);

        // Act
        await DeliverAsync(body, typeof(PlainOrder).FullName!);

        // Assert
        consumer.Consumed.ShouldBe(["A-1"]);
        VerifySettled(acks: 1, nacks: 0);
    }

    [Fact]
    public async Task ADeliveryThatFailsBeforeItsConsumerRunsIsNackedAndLogged()
    {
        // Arrange
        Use<TimeProvider>(new BrokenTimeProvider());
        await StartWorkerAsync(ConsumeOrders);

        // Act
        await DeliverAsync(
            Envelope("urn:message:order", "A-1"),
            "urn:message:order",
            new Dictionary<string, object?> { [MessageHeaders.DeliveryTime] = 1L });

        // Assert
        VerifyRejected();
        VerifyLogged(UnprocessableDeliveryEventId, typeof(InvalidOperationException));
    }

    private static string Envelope(string urn, string message) => $$"""{"messageType":"{{urn}}","message":"{{message}}"}""";

    private void UseProvider(Action<IMessagingConfigurator>? configure = null)
        => Use(TestProviders.Build(messaging =>
        {
            messaging.ConfigureMessagingOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new ReaderConverter<Order>(_reader, id => new Order(id), order => order.OrderId));
                options.JsonSerializerOptions.Converters.Add(new ReaderConverter<QuoteRequest>(_reader, sku => new QuoteRequest(sku), request => request.Sku));
            });
            messaging.ConfigureMessage<Order>(message => message.Urn = new Uri("urn:message:order"));
            messaging.ConfigureMessage<QuoteRequest>(message => message.Urn = new Uri("urn:message:quote"));
            messaging.ConfigureMessage<PlainOrder>(message => message.Urn = new Uri("urn:message:plain-order"));
            configure?.Invoke(messaging);
        }));

    private void ConsumeOrders() => Consume<OrderConsumer, Order>();

    private void ConsumePlainOrders()
    {
        Use<IEnumerable<IConsumeFilter<PlainOrder>>>([]);
        Consume<PlainOrderConsumer, PlainOrder>();
    }

    private void Consume<TConsumer, TMessage>()
        => _queue.AddConsumer(new ConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(TConsumer)),
            MessageType = new MessageType(typeof(TMessage)),
        });

    private void AnswerQuotes()
        => _queue.AddConsumer(new RequestConsumerRegistration
        {
            ConsumerType = new ConsumerType(typeof(QuoteConsumer)),
            MessageType = new MessageType(typeof(QuoteRequest)),
            ResponseType = typeof(Quote),
        });

    private async Task StartWorkerAsync(Action register)
    {
        register();
        Use(CreateInstance<QueueDispatchPlans>());
        await CreateInstance<RabbitMqConsumerWorker>().StartAsync(CancellationToken);
        _capturedConsumer.ShouldNotBeNull();
    }

    private Task DeliverAsync(
        string body,
        string type,
        IDictionary<string, object?>? headers = null,
        string? replyTo = null,
        CancellationToken? cancellationToken = null)
        => _capturedConsumer!.HandleBasicDeliverAsync(
            "consumer-tag",
            1,
            false,
            QueueName,
            QueueName,
            new BasicProperties { Type = type, ReplyTo = replyTo, Headers = headers ?? new Dictionary<string, object?>() },
            Encoding.UTF8.GetBytes(body),
            cancellationToken ?? CancellationToken);

    private void VerifyRejected()
    {
        _consumer.Consumed.ShouldBeEmpty();
        _quoteConsumer.Consumed.ShouldBeEmpty();
        VerifySettled(acks: 0, nacks: 1);
    }

    private void VerifySettled(int acks, int nacks)
    {
        _channel.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(acks));
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>()), Times.Exactly(nacks));
        _channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    private void VerifyLogged(int eventId, Type exception)
        => _logger.Verify(logger => logger.Log(
            LogLevel.Error,
            It.Is<EventId>(logged => logged.Id == eventId),
            It.IsAny<It.IsAnyType>(),
            It.Is<Exception>(logged => logged.GetType() == exception),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

    internal sealed record Order(string OrderId);
    internal sealed record PlainOrder(string OrderId);
    internal sealed record QuoteRequest(string Sku);
    internal sealed record Quote(decimal Price);

    private sealed class ReaderScript
    {
        public Exception? Failure { get; set; }
    }

    private sealed class ReaderConverter<T>(ReaderScript script, Func<string, T> create, Func<T, string> getText) : JsonConverter<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => script.Failure is { } failure ? throw failure : create(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(getText(value));
    }

    private sealed class StrictDateConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => DateTimeOffset.ParseExact(reader.GetString()!, "O", CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("O", CultureInfo.InvariantCulture));
    }

    private sealed class BrokenTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("no clock");
    }

    private sealed class OrderConsumer : IConsumer<Order>
    {
        public List<string> Consumed { get; } = [];

        public Task ConsumeAsync(IMessageContext<Order> messageContext, CancellationToken cancellationToken = default)
        {
            Consumed.Add(messageContext.Message.OrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class PlainOrderConsumer : IConsumer<PlainOrder>
    {
        public List<string> Consumed { get; } = [];

        public Task ConsumeAsync(IMessageContext<PlainOrder> messageContext, CancellationToken cancellationToken = default)
        {
            Consumed.Add(messageContext.Message.OrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class QuoteConsumer : IRequestConsumer<QuoteRequest, Quote>
    {
        public List<string> Consumed { get; } = [];

        public Task<Quote> ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
        {
            Consumed.Add(messageContext.Message.Sku);
            return Task.FromResult(new Quote(1m));
        }
    }
}
