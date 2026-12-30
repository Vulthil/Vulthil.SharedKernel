using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

public sealed class HarnessDeliveryEndTests : BaseUnitTestCase
{
    private const string OrdersQueue = "orders";
    private const string WithoutDeadLettersQueue = "without-dead-letters";
    private const string QuotesQueue = "quotes";
    private const string QuoteAuditQueue = "quote-audit";
    private const string LanesQueue = "lanes";
    private const string LeakyQueue = "leaky";
    private const int NoConsumerEventId = 1101;

    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);

    private readonly IHost _host;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly Script _script = new();
    private readonly WarningLog _warnings = new();
    private readonly InvalidOperationException _failure = new("failed");

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private IPublisher Publisher => _host.Services.GetRequiredService<IPublisher>();
    private IRequester Requester => _host.Services.GetRequiredService<IRequester>();

    public HarnessDeliveryEndTests()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.UsePartitioner<LaneMessage>(2, context => context.Message.Lane);
            messaging.ConfigureQueue(OrdersQueue, queue =>
            {
                queue.AddConsumer<OrderConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(2)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue(WithoutDeadLettersQueue, queue => queue.AddConsumer<InvoiceConsumer>());
            messaging.ConfigureQueue(QuotesQueue, queue =>
            {
                queue.AddRequestConsumer<QuoteConsumer>();
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue(QuoteAuditQueue, queue =>
            {
                queue.AddConsumer<QuoteAuditConsumer>();
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue(LanesQueue, queue =>
            {
                queue.AddConsumer<LaneConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue(LeakyQueue, queue =>
            {
                queue.AddConsumer<LeakyConsumer>();
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("leaky-audit", queue => queue.AddConsumer<LeakyAuditConsumer>());
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(_script);
        builder.Services.AddScoped<LeakyService>();
        builder.Logging.AddProvider(_warnings);
        _host = builder.Build();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _host.Dispose();
        _warnings.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task ASentMessageThatNoConsumerOfItsQueueHandlesIsKeptForAReplayAndTheSendCompletes()
    {
        // Arrange
        var message = new Unhandled("A-1");

        // Act
        await SendAsync(OrdersQueue, message);

        // Assert
        Harness.Sent<Unhandled>().ShouldHaveSingleItem().Message.ShouldBe(message);
        Harness.Consumed<Unhandled>().ShouldBeEmpty();
        Harness.Published<Fault<Unhandled>>().ShouldBeEmpty();
        _script.Runs.ShouldBeEmpty();
        (await ReplayAsync(OrdersQueue)).ShouldBe(1);
    }

    [Theory]
    [InlineData(OrdersQueue)]
    [InlineData(WithoutDeadLettersQueue)]
    public async Task ASentMessageThatNoConsumerOfItsQueueHandlesIsLoggedWithTheQueueAndTheMessageType(string queue)
    {
        // Arrange
        var messageType = _host.Services.GetRequiredService<IMessageConfigurationProvider>().GetUrn(typeof(Unhandled)).AbsoluteUri;

        // Act
        await SendAsync(queue, new Unhandled("A-1"));

        // Assert
        var (eventId, text) = _warnings.Entries.ShouldHaveSingleItem();
        eventId.ShouldBe(NoConsumerEventId);
        text.ShouldContain($"'{queue}'");
        text.ShouldContain($"'{messageType}'");
    }

    [Fact]
    public async Task AReplayKeepsTheMessageThatStillHasNoConsumerAndDeliversTheOthers()
    {
        // Arrange
        _script.OnOrder = _ => throw _failure;
        await SendAsync(OrdersQueue, new Unhandled("A-1"));
        await SendAsync(OrdersQueue, new OrderPlaced("A-2"));
        _script.OnOrder = _ => { };
        _script.Runs.Clear();

        // Act
        var replayed = await ReplayAsync(OrdersQueue);

        // Assert
        replayed.ShouldBe(2);
        _script.Runs.ShouldBe(["order:A-2"]);
        (await ReplayAsync(OrdersQueue)).ShouldBe(1);
        _script.Runs.ShouldBe(["order:A-2"]);
    }

    [Fact]
    public async Task AStubRunsForASentMessageThatNoConsumerOfItsQueueHandlesAndTheMessageIsStillKept()
    {
        // Arrange
        Harness.Handle<Unhandled>(context => RecordAsync($"stub:{context.Message.Id}"));

        // Act
        await SendAsync(OrdersQueue, new Unhandled("A-1"));

        // Assert
        _script.Runs.ShouldBe(["stub:A-1"]);
        (await ReplayAsync(OrdersQueue)).ShouldBe(1);
        _script.Runs.ShouldBe(["stub:A-1"]);
    }

    [Fact]
    public async Task ADelayedSendThatNoConsumerOfItsQueueHandlesIsKeptAtItsDeliveryTime()
    {
        // Arrange
        await SendAsync(OrdersQueue, new Unhandled("A-1"), context => context.SetDeliveryTime(_timeProvider.GetUtcNow() + Delay));
        var keptBefore = await ReplayAsync(OrdersQueue);

        // Act
        _timeProvider.Advance(Delay);
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        keptBefore.ShouldBe(0);
        (await ReplayAsync(OrdersQueue)).ShouldBe(1);
    }

    [Fact]
    public async Task APublishedMessageThatNoQueueConsumesIsNotKeptAndNotLogged()
    {
        // Arrange
        var message = new Unhandled("A-1");

        // Act
        await Publisher.PublishAsync(message, CancellationToken);

        // Assert
        _warnings.Entries.ShouldBeEmpty();
        (await ReplayAsync(OrdersQueue)).ShouldBe(0);
    }

    [Fact]
    public async Task ASendToAQueueThatTheAppDoesNotConfigureIsNotLogged()
    {
        // Arrange
        var message = new Unhandled("A-1");

        // Act
        await SendAsync("another-service", message);

        // Assert
        _warnings.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASentRequestTypeRunsTheRequestConsumerOfItsQueueAndNobodyGetsTheReply(bool consumerThrows)
    {
        // Arrange
        _script.OnQuote = () => consumerThrows ? throw _failure : new Quote(1m);

        // Act
        await SendAsync(QuotesQueue, new QuoteRequest("sku-1"));

        // Assert
        _script.Runs.ShouldBe(["quote:sku-1"]);
        Harness.Consumed<QuoteRequest>().Count.ShouldBe(consumerThrows ? 0 : 1);
        Harness.Published<Fault<QuoteRequest>>().ShouldBeEmpty();
        (await ReplayAsync(QuotesQueue)).ShouldBe(0);
    }

    [Fact]
    public async Task APublishedRequestTypeRunsTheRequestConsumerAndTheConsumersOfEveryQueue()
    {
        // Arrange
        var message = new QuoteRequest("sku-1");

        // Act
        await Publisher.PublishAsync(message, CancellationToken);

        // Assert
        _script.Runs.ShouldBe(["quote:sku-1", "quote-audit:sku-1"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestAlsoRunsTheConsumersOfTheRequestTypeAndGetsItsReply(bool withResponder)
    {
        // Arrange
        if (withResponder)
        {
            Harness.Respond<QuoteRequest, Quote>(_ => new Quote(1m));
        }

        // Act
        var result = await RequestQuoteAsync(new QuoteRequest("sku-1"));

        // Assert
        result.Value.Price.ShouldBe(1m);
        _script.Runs.ShouldBe(withResponder ? ["quote-audit:sku-1"] : ["quote:sku-1", "quote-audit:sku-1"]);
    }

    [Fact]
    public async Task ARequestGetsItsReplyWhenAConsumerOfTheRequestTypeFailsForGood()
    {
        // Arrange
        _script.OnQuoteAudit = () => throw _failure;

        // Act
        var result = await RequestQuoteAsync(new QuoteRequest("sku-1"));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        Harness.Published<Fault<QuoteRequest>>().ShouldHaveSingleItem();
        (await ReplayAsync(QuotesQueue)).ShouldBe(0);
        (await ReplayAsync(QuoteAuditQueue)).ShouldBe(1);
    }

    [Fact]
    public async Task ARequestThatCannotBeWrittenIsAFailureWithTheReason()
    {
        // Arrange
        var request = new QuoteRequest("sku-1") { Attachment = new Unwritable() };

        // Act
        var result = await RequestQuoteAsync(request);

        // Assert
        result.Error.Code.ShouldBe("Messaging.Request.Publish");
        result.Error.Description.ShouldContain(UnwritableConverter.Reason);
        Harness.Requested<QuoteRequest>().ShouldBeEmpty();
        _script.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADelayedRetryReadsTheMessageAgain()
    {
        // Arrange
        var seen = new List<(int Changes, int RetryCount, bool Redelivered)>();
        _script.OnOrder = context =>
        {
            seen.Add((context.Message.Changes, context.RetryCount, context.Redelivered));
            context.Message.Changes++;
            if (context.RetryCount < 2)
            {
                throw _failure;
            }
        };

        // Act
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);

        // Assert
        seen.ShouldBe([(0, 0, false), (0, 1, false), (0, 2, false)]);
        Harness.Consumed<OrderPlaced>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARetryOfAPartitionedQueueRunsWithTheSameMessage()
    {
        // Arrange
        var seen = new List<LaneMessage>();
        _script.OnLane = message =>
        {
            seen.Add(message);
            if (seen.Count == 1)
            {
                throw _failure;
            }
        };

        // Act
        await Publisher.PublishAsync(new LaneMessage("lane-1"), CancellationToken);

        // Assert
        seen.Count.ShouldBe(2);
        seen[1].ShouldBeSameAs(seen[0]);
    }

    [Fact]
    public async Task AMessageWhoseScopeCannotBeDisposedIsKeptAndTheOtherQueuesAndTheStubsStillGetIt()
    {
        // Arrange
        _script.OnDispose = () => throw _failure;
        Harness.Handle<LeakyMessage>(context => RecordAsync($"stub:{context.Message.Id}"));

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new LeakyMessage("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["leaky:A-1", "leaky-audit:A-1", "stub:A-1"]);
        _script.OnDispose = () => { };
        (await ReplayAsync(LeakyQueue)).ShouldBe(1);
    }

    [Fact]
    public async Task ATokenThatEndsTheDeliveryBetweenTwoRetriesStopsTheRetriesAndKeepsNothing()
    {
        // Arrange
        using var deliveryEnd = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        _script.OnOrder = _ =>
        {
            deliveryEnd.Cancel();
            throw _failure;
        };

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new OrderPlaced("A-1"), deliveryEnd.Token));

        // Assert
        thrown.ShouldBeAssignableTo<OperationCanceledException>();
        _script.Runs.ShouldBe(["order:A-1"]);
        (await ReplayAsync(OrdersQueue)).ShouldBe(0);
    }

    private async Task SendAsync<TMessage>(string queue, TMessage message, Action<IPublishContext>? configure = null)
        where TMessage : notnull
    {
        var endpoint = await _host.Services.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri($"queue:{queue}"), CancellationToken);
        await endpoint.SendAsync(message, context =>
        {
            configure?.Invoke(context);
            return ValueTask.CompletedTask;
        }, CancellationToken);
    }

    private Task<int> ReplayAsync(string queue)
        => _host.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync(queue, cancellationToken: CancellationToken);

    private Task<Result<Quote>> RequestQuoteAsync(QuoteRequest request) => Requester.RequestAsync<QuoteRequest, Quote>(request, CancellationToken);

    private Task RecordAsync(string run)
    {
        _script.Runs.Enqueue(run);
        return Task.CompletedTask;
    }

    public sealed record Unhandled(string Id);
    public sealed record InvoiceCreated(string Id);
    public sealed record LaneMessage(string Lane);
    public sealed record LeakyMessage(string Id);
    public sealed record Quote(decimal Price);

    public sealed record OrderPlaced(string OrderId)
    {
        public int Changes { get; set; }
    }

    public sealed record QuoteRequest(string Sku)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Unwritable? Attachment { get; init; }
    }

    [JsonConverter(typeof(UnwritableConverter))]
    public sealed record Unwritable;

    public sealed class UnwritableConverter : JsonConverter<Unwritable>
    {
        public const string Reason = "This value cannot be written.";

        public override Unwritable Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new();

        public override void Write(Utf8JsonWriter writer, Unwritable value, JsonSerializerOptions options) => throw new InvalidOperationException(Reason);
    }

    public sealed class Script
    {
        public ConcurrentQueue<string> Runs { get; } = new();

        public Action<IMessageContext<OrderPlaced>> OnOrder { get; set; } = _ => { };

        public Action<LaneMessage> OnLane { get; set; } = _ => { };

        public Action OnQuoteAudit { get; set; } = () => { };

        public Action OnDispose { get; set; } = () => { };

        public Func<Quote> OnQuote { get; set; } = () => new Quote(1m);
    }

    public sealed class OrderConsumer(Script script) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"order:{messageContext.Message.OrderId}");
            script.OnOrder(messageContext);
            return Task.CompletedTask;
        }
    }

    public sealed class InvoiceConsumer(Script script) : IConsumer<InvoiceCreated>
    {
        public Task ConsumeAsync(IMessageContext<InvoiceCreated> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"invoice:{messageContext.Message.Id}");
            return Task.CompletedTask;
        }
    }

    public sealed class QuoteConsumer(Script script) : IRequestConsumer<QuoteRequest, Quote>
    {
        public Task<Quote> ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"quote:{messageContext.Message.Sku}");
            return Task.FromResult(script.OnQuote());
        }
    }

    public sealed class QuoteAuditConsumer(Script script) : IConsumer<QuoteRequest>
    {
        public Task ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"quote-audit:{messageContext.Message.Sku}");
            script.OnQuoteAudit();
            return Task.CompletedTask;
        }
    }

    public sealed class LaneConsumer(Script script) : IConsumer<LaneMessage>
    {
        public Task ConsumeAsync(IMessageContext<LaneMessage> messageContext, CancellationToken cancellationToken = default)
        {
            script.OnLane(messageContext.Message);
            return Task.CompletedTask;
        }
    }

    public sealed class LeakyConsumer(Script script, LeakyService service) : IConsumer<LeakyMessage>
    {
        public Task ConsumeAsync(IMessageContext<LeakyMessage> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"{service.Name}:{messageContext.Message.Id}");
            return Task.CompletedTask;
        }
    }

    public sealed class LeakyAuditConsumer(Script script) : IConsumer<LeakyMessage>
    {
        public Task ConsumeAsync(IMessageContext<LeakyMessage> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"leaky-audit:{messageContext.Message.Id}");
            return Task.CompletedTask;
        }
    }

    public sealed class LeakyService(Script script) : IDisposable
    {
        public string Name { get; } = "leaky";

        public void Dispose() => script.OnDispose();
    }

    private sealed class WarningLog : ILoggerProvider
    {
        public ConcurrentQueue<(int EventId, string Text)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName)
            => categoryName.StartsWith("Vulthil.Messaging.TestHarness", StringComparison.Ordinal) ? new Logger(this) : NullLogger.Instance;

        public void Dispose()
        {
        }

        private sealed class Logger(WarningLog log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    log.Entries.Enqueue((eventId.Id, formatter(state, exception)));
                }
            }
        }
    }
}
