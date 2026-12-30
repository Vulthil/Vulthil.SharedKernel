using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

/// <summary>
/// Pins what happens to a message whose JSON a queue cannot read as its message type: as on the broker, that queue
/// dead-letters it and the rest of the delivery goes on, but the test still gets the exception from its own call.
/// </summary>
public sealed class HarnessUnreadableMessageTests : BaseUnitTestCase
{
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);

    private readonly IHost _host;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly Script _script = new();
    private readonly InvalidOperationException _failure = new("unreadable");

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private IPublisher Publisher => _host.Services.GetRequiredService<IPublisher>();
    private IRequester Requester => _host.Services.GetRequiredService<IRequester>();
    private IDeadLetterReplayer Replayer => _host.Services.GetRequiredService<IDeadLetterReplayer>();

    public HarnessUnreadableMessageTests()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureMessagingOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new ScriptedConverter<OrderPlaced>(_script, id => new OrderPlaced(id), order => order.OrderId));
                options.JsonSerializerOptions.Converters.Add(new ScriptedConverter<QuoteRequest>(_script, sku => new QuoteRequest(sku), request => request.Sku));
            });
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<OrderConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("audit", queue => queue.AddConsumer<AuditConsumer>());
            messaging.ConfigureQueue("quotes", queue =>
            {
                queue.AddRequestConsumer<QuoteConsumer>();
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("carts", queue => queue.AddConsumer<CartConsumer>());
            messaging.ConfigureQueue("odd", queue =>
            {
                queue.AddConsumer<OddConsumer<WithInterface>>();
                queue.AddConsumer<OddConsumer<WithGuard>>();
                queue.AddConsumer<OddConsumer<WithMissingMember>>();
                queue.AddConsumer<OddConsumer<WrittenAsNull>>();
                queue.UseDeadLetterQueue();
            });
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(_script);
        _host = builder.Build();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _host.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AMessageThatOneQueueCannotReadStillReachesTheOtherQueuesAndTheStubs()
    {
        // Arrange
        FailTheFirstRead();
        Harness.Handle<OrderPlaced>(context => RecordAsync($"stub:{context.Message.OrderId}"));

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["audit:A-1", "stub:A-1"]);
        Harness.Published<Fault<OrderPlaced>>().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASentMessageThatItsQueueCannotReadStillReachesTheStubsAndIsKeptForAReplay()
    {
        // Arrange
        FailTheFirstRead();
        Harness.Handle<OrderPlaced>(context => RecordAsync($"stub:{context.Message.OrderId}"));
        var endpoint = await _host.Services.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri("queue:orders"), CancellationToken);

        // Act
        var thrown = await Record.ExceptionAsync(() => endpoint.SendAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["stub:A-1"]);
        (await ReplayAsync("orders")).ShouldBe(1);
    }

    [Fact]
    public async Task AMessageThatAQueueCannotReadIsReadOnceAndKeptForAReplay()
    {
        // Arrange
        FailTheFirstRead();
        await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));
        var readsOfThePublish = _script.Reads;
        _script.Runs.Clear();

        // Act
        var replayed = await ReplayAsync("orders");
        var replayedAgain = await ReplayAsync("orders");

        // Assert
        readsOfThePublish.ShouldBe(2);
        replayed.ShouldBe(1);
        replayedAgain.ShouldBe(0);
        _script.Runs.ShouldBe(["order:A-1"]);
    }

    [Fact]
    public async Task AReplayKeepsTheMessageThatStillCannotBeReadAndDeliversTheOthers()
    {
        // Arrange
        _script.OnRead = _ => _failure;
        await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));
        await Record.ExceptionAsync(() => PublishOrderAsync("A-2"));
        _script.OnRead = orderId => orderId == "A-1" ? _failure : null;

        // Act
        var thrown = await Record.ExceptionAsync(() => ReplayAsync("orders"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["order:A-2"]);
        _script.OnRead = _ => null;
        (await ReplayAsync("orders")).ShouldBe(1);
        _script.Runs.ShouldBe(["order:A-2", "order:A-1"]);
    }

    [Fact]
    public Task AnInterfaceThatCannotBeReadIsDeadLettered()
        => ShouldBeDeadLetteredAsync<WithInterface, NotSupportedException>(new WithInterface(new Animal()));

    [Fact]
    public Task AConstructorThatRejectsTheValuesIsDeadLettered()
        => ShouldBeDeadLetteredAsync<WithGuard, ArgumentOutOfRangeException>(WithGuard.Invalid);

    [Fact]
    public Task AMissingRequiredMemberIsDeadLettered()
        => ShouldBeDeadLetteredAsync<WithMissingMember, JsonException>(new WithMissingMember { Name = null });

    [Fact]
    public Task AMessageWrittenAsNullIsDeadLettered()
        => ShouldBeDeadLetteredAsync<WrittenAsNull, InvalidOperationException>(new WrittenAsNull());

    [Fact]
    public async Task AConsumerFinishesItsPublishOfAMessageThatAQueueCannotReadAndTheOutermostPublishThrows()
    {
        // Arrange
        FailTheFirstRead();
        _script.OnCart = context => context.PublishAsync(new OrderPlaced(context.Message.OrderId));

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new CartClosed("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["audit:A-1", "cart:A-1"]);
        Harness.Published<Fault<CartClosed>>().ShouldBeEmpty();
        (await ReplayAsync("orders")).ShouldBe(1);
    }

    [Fact]
    public async Task AQueueThatCannotReadTheMessageComesBeforeAStubThatThrows()
    {
        // Arrange
        var assertion = new InvalidOperationException("assertion");
        FailTheFirstRead();
        Harness.Handle<OrderPlaced>(_ => throw assertion);

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.InnerExceptions.ShouldBe([_failure, assertion]);
    }

    [Fact]
    public async Task ADelayedMessageThatAQueueCannotReadIsThrownByTheNextWait()
    {
        // Arrange
        FailTheFirstRead();
        await Publisher.PublishAsync(new OrderPlaced("A-1"), context =>
        {
            context.SetDeliveryTime(_timeProvider.GetUtcNow() + Delay);
            return ValueTask.CompletedTask;
        }, CancellationToken);
        _timeProvider.Advance(Delay);

        // Act
        var thrown = await Record.ExceptionAsync(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Runs.ShouldBe(["audit:A-1"]);
        (await ReplayAsync("orders")).ShouldBe(1);
    }

    [Fact]
    public async Task ARequestThatItsQueueCannotReadThrowsAndStaysInTheDeadLetterQueue()
    {
        // Arrange
        _script.OnRead = _ => _failure;

        // Act
        var thrown = await Record.ExceptionAsync(() => RequestQuoteAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        (await Record.ExceptionAsync(() => ReplayAsync("quotes"))).ShouldBeSameAs(_failure);
        _script.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConsumerGetsATimeoutForARequestThatNobodyCanReadAndTheOutermostPublishThrows(bool withResponder)
    {
        // Arrange
        Result<Quote>? reply = null;
        _script.OnRead = _ => _failure;
        _script.OnCart = async context => reply = await RequestQuoteAsync(context.CancellationToken);
        if (withResponder)
        {
            Harness.Respond<QuoteRequest, Quote>(_ => new Quote(1m));
        }

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new CartClosed("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        reply.ShouldNotBeNull().Error.Code.ShouldBe("Messaging.Request.Timeout");
        _script.Runs.ShouldBe(["cart:A-1"]);
        Harness.Published<Fault<CartClosed>>().ShouldBeEmpty();
    }

    private async Task ShouldBeDeadLetteredAsync<TMessage, TException>(TMessage message)
        where TMessage : notnull
        where TException : Exception
    {
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(message, CancellationToken));
        var thrownByReplay = await Record.ExceptionAsync(() => ReplayAsync("odd"));
        var thrownByNextReplay = await Record.ExceptionAsync(() => ReplayAsync("odd"));

        thrown.ShouldBeOfType<TException>();
        thrownByReplay.ShouldBeOfType<TException>();
        thrownByNextReplay.ShouldBeOfType<TException>();
        Harness.Published<TMessage>().ShouldHaveSingleItem();
        Harness.Published<Fault<TMessage>>().ShouldBeEmpty();
        _script.Runs.ShouldBeEmpty();
    }

    private void FailTheFirstRead() => _script.OnRead = _ => _script.Reads == 1 ? _failure : null;

    private Task RecordAsync(string run)
    {
        _script.Runs.Enqueue(run);
        return Task.CompletedTask;
    }

    private Task PublishOrderAsync(string orderId) => Publisher.PublishAsync(new OrderPlaced(orderId), CancellationToken);

    private Task<int> ReplayAsync(string queue) => Replayer.ReplayAsync(queue, cancellationToken: CancellationToken);

    private Task<Result<Quote>> RequestQuoteAsync(CancellationToken cancellationToken)
        => Requester.RequestAsync<QuoteRequest, Quote>(new QuoteRequest("sku-1"), cancellationToken);

    public sealed record OrderPlaced(string OrderId);
    public sealed record CartClosed(string OrderId);
    public sealed record QuoteRequest(string Sku);
    public sealed record Quote(decimal Price);

    public interface IAnimal;
    public sealed record Animal : IAnimal;
    public sealed record WithInterface(IAnimal Animal);

    public sealed record WithGuard
    {
        public static WithGuard Invalid { get; } = new(0) { Count = -1 };

        public int Count { get; private init; }

        public WithGuard(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            Count = count;
        }
    }

    public sealed record WithMissingMember
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public required string? Name { get; init; }
    }

    [JsonConverter(typeof(NullConverter))]
    public sealed record WrittenAsNull;

    public sealed class Script
    {
        public Func<string, Exception?> OnRead { get; set; } = _ => null;

        public Func<IMessageContext<CartClosed>, Task> OnCart { get; set; } = _ => Task.CompletedTask;

        public int Reads { get; set; }

        public ConcurrentQueue<string> Runs { get; } = new();
    }

    public sealed class ScriptedConverter<T>(Script script, Func<string, T> create, Func<T, string> getText) : JsonConverter<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var text = reader.GetString()!;
            script.Reads++;
            return script.OnRead(text) is { } failure ? throw failure : create(text);
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(getText(value));
    }

    public sealed class NullConverter : JsonConverter<WrittenAsNull>
    {
        public override WrittenAsNull Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new();

        public override void Write(Utf8JsonWriter writer, WrittenAsNull value, JsonSerializerOptions options) => writer.WriteNullValue();
    }

    public sealed class OrderConsumer(Script script) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"order:{messageContext.Message.OrderId}");
            return Task.CompletedTask;
        }
    }

    public sealed class AuditConsumer(Script script) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"audit:{messageContext.Message.OrderId}");
            return Task.CompletedTask;
        }
    }

    public sealed class CartConsumer(Script script) : IConsumer<CartClosed>
    {
        public async Task ConsumeAsync(IMessageContext<CartClosed> messageContext, CancellationToken cancellationToken = default)
        {
            await script.OnCart(messageContext);
            script.Runs.Enqueue($"cart:{messageContext.Message.OrderId}");
        }
    }

    public sealed class OddConsumer<TMessage>(Script script) : IConsumer<TMessage>
        where TMessage : notnull
    {
        public Task ConsumeAsync(IMessageContext<TMessage> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"odd:{messageContext.Message}");
            return Task.CompletedTask;
        }
    }

    public sealed class QuoteConsumer(Script script) : IRequestConsumer<QuoteRequest, Quote>
    {
        public Task<Quote> ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
        {
            script.Runs.Enqueue($"quote:{messageContext.Message.Sku}");
            return Task.FromResult(new Quote(1m));
        }
    }
}
