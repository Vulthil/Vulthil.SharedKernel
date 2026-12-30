using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

/// <summary>
/// Pins who gets the exception of a stub when a consumer or another stub makes the call that runs it: the test, from its
/// own call, and never the consumer, because on a broker the consumer cannot see what another service does.
/// </summary>
public sealed class HarnessNestedStubFailureTests : BaseUnitTestCase
{
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly IHost _host;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly Script _script = new();
    private readonly InvalidOperationException _failure = new("assertion");

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private IPublisher Publisher => _host.Services.GetRequiredService<IPublisher>();
    private IRequester Requester => _host.Services.GetRequiredService<IRequester>();
    private IDeadLetterReplayer Replayer => _host.Services.GetRequiredService<IDeadLetterReplayer>();

    public HarnessNestedStubFailureTests()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<OrderConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("shipments", queue => queue.AddConsumer<ShipmentConsumer>());
            messaging.ConfigureQueue("quotes", queue => queue.AddRequestConsumer<QuoteConsumer>());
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
    public async Task AConsumerFinishesItsPublishAndTheOutermostPublishThrowsWhatTheStubThrew()
    {
        // Arrange
        _script.OnOrder = context => context.PublishAsync(new OrderShipped(context.Message.OrderId));
        Harness.Handle<OrderShipped>(_ => ThrowFromTheStub(_failure));

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _failure.StackTrace.ShouldNotBeNull().ShouldContain(nameof(ThrowFromTheStub));
        _script.Finished.ShouldBe(["shipment:A-1", "order:A-1"]);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task AConsumerFinishesItsSendAndTheOutermostSendThrowsWhatTheStubThrew()
    {
        // Arrange
        _script.OnOrder = context => context.SendAsync(new Uri("queue:shipments"), new OrderShipped(context.Message.OrderId));
        Harness.Handle<OrderShipped>(_ => throw _failure);
        var endpoint = await _host.Services.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri("queue:orders"), CancellationToken);

        // Act
        var thrown = await Record.ExceptionAsync(() => endpoint.SendAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["shipment:A-1", "order:A-1"]);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task TheOutermostPublishThrowsTheExceptionsOfEveryDepthInTheOrderOfTheStubs()
    {
        // Arrange
        _script.OnOrder = context => context.PublishAsync(new OrderShipped(context.Message.OrderId));
        _script.OnShipped = context => context.PublishAsync(new OrderInvoiced(context.Message.OrderId));
        Harness.Handle<OrderPlaced>(_ => throw new InvalidOperationException("placed"));
        Harness.Handle<OrderShipped>(_ => throw new InvalidOperationException("shipped"));
        Harness.Handle<OrderInvoiced>(_ => throw new InvalidOperationException("invoiced"));

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["invoiced", "shipped", "placed"]);
        _script.Finished.ShouldBe(["shipment:A-1", "order:A-1"]);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task AStubFinishesItsPublishAlsoWhenTheStubOfThatMessageThrows()
    {
        // Arrange
        Harness.Handle<OrderPlaced>(async context =>
        {
            await context.PublishAsync(new OrderShipped(context.Message.OrderId));
            _script.Finished.Enqueue("stub");
        });
        Harness.Handle<OrderShipped>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldContain("stub");
    }

    [Fact]
    public async Task AConsumerThatCatchesTheExceptionsOfItsPublishDoesNotSeeTheOneOfTheStub()
    {
        // Arrange
        var caught = false;
        _script.OnOrder = async context =>
        {
            try
            {
                await context.PublishAsync(new OrderShipped(context.Message.OrderId));
            }
            catch (InvalidOperationException)
            {
                caught = true;
            }
        };
        Harness.Handle<OrderShipped>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        caught.ShouldBeFalse();
    }

    [Fact]
    public async Task PublishesThatAConsumerMakesAtTheSameTimeLoseNoExceptionOfAStub()
    {
        // Arrange
        const int Publishes = 200;
        _script.OnOrder = context => Task.WhenAll(Enumerable.Range(0, Publishes)
            .Select(number => Task.Run(() => context.PublishAsync(new OrderInvoiced($"{number}")))));
        Harness.Handle<OrderInvoiced>(async context =>
        {
            await Task.Yield();
            throw new InvalidOperationException(context.Message.OrderId);
        });

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(Enumerable.Range(0, Publishes).Select(number => $"{number}"), ignoreOrder: true);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task APublishThatNobodyWaitsForThrowsWhatItsStubThrewAfterTheOutermostPublishWasComplete()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forgotten = Task.CompletedTask;
        _script.OnOrder = context =>
        {
            forgotten = context.PublishAsync(new OrderShipped(context.Message.OrderId));
            return Task.CompletedTask;
        };
        _script.OnShipped = async context =>
        {
            await gate.Task.WaitAsync(Patience);
            await context.PublishAsync(new OrderInvoiced(context.Message.OrderId));
        };
        Harness.Handle<OrderInvoiced>(_ => throw _failure);

        // Act
        await PublishOrderAsync("A-1");
        gate.SetResult();
        var thrown = await Record.ExceptionAsync(() => forgotten);

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["order:A-1", "shipment:A-1"]);
        Harness.Published<Fault<OrderShipped>>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStubThatThrowsBeforeTheOutermostPublishIsCompleteIsSeenThereAlsoWhenNobodyWaitsForItsPublish()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forgotten = Task.CompletedTask;
        _script.OnOrder = context =>
        {
            forgotten = context.PublishAsync(new OrderInvoiced(context.Message.OrderId));
            return Task.CompletedTask;
        };
        Harness.Handle<OrderInvoiced>(_ => throw _failure);
        Harness.Handle<OrderInvoiced>(async _ =>
        {
            await gate.Task.WaitAsync(Patience);
            throw new InvalidOperationException("late");
        });

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));
        gate.SetResult();
        var thrownLate = await Record.ExceptionAsync(() => forgotten);

        // Assert
        thrown.ShouldBeSameAs(_failure);
        thrownLate.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("late");
    }

    [Fact]
    public async Task ADelayedMessageOfAConsumerGivesTheExceptionOfItsStubToTheNextWait()
    {
        // Arrange
        _script.OnOrder = context => PublishForLaterAsync(context, new OrderShipped(context.Message.OrderId));
        Harness.Handle<OrderShipped>(_ => throw _failure);

        // Act
        await PublishOrderAsync("A-1");
        _timeProvider.Advance(Delay);
        var thrown = await Record.ExceptionAsync(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["order:A-1", "shipment:A-1"]);
    }

    [Fact]
    public async Task ADelayedMessageThatBecomesDueDuringAnotherDeliveryStillGivesTheExceptionToTheNextWait()
    {
        // Arrange
        _script.OnOrder = async context =>
        {
            await PublishForLaterAsync(context, new OrderShipped(context.Message.OrderId));
            _timeProvider.Advance(Delay);
        };
        Harness.Handle<OrderShipped>(_ => throw _failure);

        // Act
        await PublishOrderAsync("A-1");
        var thrown = await Record.ExceptionAsync(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["shipment:A-1", "order:A-1"]);
    }

    [Fact]
    public async Task TheConsumerOfADelayedMessageFinishesItsPublishAndTheNextWaitThrowsWhatTheStubThrew()
    {
        // Arrange
        _script.OnOrder = context => context.PublishAsync(new OrderShipped(context.Message.OrderId));
        Harness.Handle<OrderShipped>(_ => throw _failure);
        await Publisher.PublishAsync(new OrderPlaced("A-1"), SetDeliveryTime, CancellationToken);
        _timeProvider.Advance(Delay);

        // Act
        var thrown = await Record.ExceptionAsync(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["shipment:A-1", "order:A-1"]);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task ARequestThrowsWhatAStubThrewAfterTheRequestConsumerFinished()
    {
        // Arrange
        _script.OnQuote = context => context.PublishAsync(new OrderInvoiced(context.Message.Sku));
        Harness.Handle<OrderInvoiced>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => RequestQuoteAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _script.Finished.ShouldBe(["quote:sku-1"]);
    }

    [Fact]
    public async Task ARequestThrowsWhatAStubThrewAfterTheResponderFinished()
    {
        // Arrange
        var publish = Task.CompletedTask;
        Harness.Respond<QuoteRequest, Quote>(context =>
        {
            publish = context.PublishAsync(new OrderInvoiced(context.Message.Sku));
            return new Quote(1m);
        });
        Harness.Handle<OrderInvoiced>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => RequestQuoteAsync(CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        publish.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task ARequestThatAConsumerMakesReturnsItsReplyAndTheOutermostPublishThrowsWhatTheStubThrew()
    {
        // Arrange
        Result<Quote>? reply = null;
        _script.OnOrder = async context => reply = await RequestQuoteAsync(context.CancellationToken);
        _script.OnQuote = context => context.PublishAsync(new OrderInvoiced(context.Message.Sku));
        Harness.Handle<OrderInvoiced>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        reply.ShouldNotBeNull().Value.Price.ShouldBe(1m);
        await ShouldHaveNoFailedOrderAsync();
    }

    [Fact]
    public async Task ARequestThatItsTokenEndsStillThrowsWhatAStubThrewBeforeThat()
    {
        // Arrange
        using var request = new CancellationTokenSource();
        _script.OnQuote = async context =>
        {
            await context.PublishAsync(new OrderInvoiced(context.Message.Sku));
            await request.CancelAsync();
            context.CancellationToken.ThrowIfCancellationRequested();
        };
        Harness.Handle<OrderInvoiced>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => RequestQuoteAsync(request.Token));

        // Assert
        thrown.ShouldBeSameAs(_failure);
    }

    [Fact]
    public async Task TwoPublishesAtTheSameTimeEachThrowOnlyWhatTheirOwnStubsThrew()
    {
        // Arrange
        var running = 0;
        var bothRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _script.OnOrder = async context =>
        {
            if (Interlocked.Increment(ref running) == 2)
            {
                bothRun.SetResult();
            }

            await bothRun.Task.WaitAsync(Patience);
            await context.PublishAsync(new OrderShipped(context.Message.OrderId));
        };
        Harness.Handle<OrderShipped>(context => throw new InvalidOperationException(context.Message.OrderId));

        // Act
        var first = PublishOrderAsync("A-1");
        var second = PublishOrderAsync("A-2");
        var thrownByFirst = await Record.ExceptionAsync(() => first);
        var thrownBySecond = await Record.ExceptionAsync(() => second);

        // Assert
        thrownByFirst.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("A-1");
        thrownBySecond.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("A-2");
    }

    [Fact]
    public async Task ATokenThatEndsTheOutermostPublishKeepsTheExceptionOfANestedStubAsTheInnerException()
    {
        // Arrange
        using var publish = new CancellationTokenSource();
        _script.OnOrder = async context =>
        {
            await context.PublishAsync(new OrderShipped(context.Message.OrderId));
            await publish.CancelAsync();
            context.CancellationToken.ThrowIfCancellationRequested();
        };
        Harness.Handle<OrderShipped>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new OrderPlaced("A-1"), publish.Token));

        // Assert
        var canceled = thrown.ShouldBeOfType<OperationCanceledException>();
        canceled.InnerException.ShouldBeSameAs(_failure);
        canceled.CancellationToken.ShouldBe(publish.Token);
    }

    [Fact]
    public async Task ATokenThatEndsOnlyThePublishOfAConsumerStillCancelsThatPublish()
    {
        // Arrange
        using var nested = new CancellationTokenSource();
        Exception? seenByTheConsumer = null;
        _script.OnOrder = async context => seenByTheConsumer = await Record.ExceptionAsync(
            () => Publisher.PublishAsync(new OrderShipped(context.Message.OrderId), nested.Token));
        Harness.Handle<OrderShipped>(_ => throw _failure);
        Harness.Handle<OrderShipped>(async context =>
        {
            await nested.CancelAsync();
            context.CancellationToken.ThrowIfCancellationRequested();
        });

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishOrderAsync("A-1"));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        seenByTheConsumer.ShouldBeOfType<OperationCanceledException>().InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task AResetDropsWhatANestedStubThrewInTheDelayedDeliveryThatItEnds()
    {
        // Arrange
        var stubHasRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _script.OnOrder = async context =>
        {
            await context.PublishAsync(new OrderShipped(context.Message.OrderId));
            stubHasRun.SetResult();
            await new TaskCompletionSource().Task.WaitAsync(context.CancellationToken);
        };
        Harness.Handle<OrderShipped>(_ => throw _failure);
        await Publisher.PublishAsync(new OrderPlaced("A-1"), SetDeliveryTime, CancellationToken);
        _timeProvider.Advance(Delay);
        await stubHasRun.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await _host.Services.GetRequiredService<IResettableTestState>().ResetAsync(CancellationToken).AsTask().WaitAsync(Patience, CancellationToken);

        // Assert
        await Harness.WaitForDueMessagesAsync(CancellationToken);
        _script.Finished.ShouldBe(["shipment:A-1"]);
    }

    [Fact]
    public async Task AReplayThatAConsumerMakesReturnsItsCountAndTheOutermostPublishThrowsWhatTheFaultStubThrew()
    {
        // Arrange
        _script.OnOrder = _ => throw new InvalidOperationException("the order fails");
        await PublishOrderAsync("A-1");
        var replayed = 0;
        _script.OnShipped = async context => replayed = await Replayer.ReplayAsync("orders", cancellationToken: context.CancellationToken);
        Harness.Handle<Fault<OrderPlaced>>(_ => throw _failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new OrderShipped("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        replayed.ShouldBe(1);
        _script.Finished.ShouldBe(["shipment:A-1"]);
    }

    private static Task ThrowFromTheStub(Exception exception) => throw exception;

    private Task PublishOrderAsync(string orderId) => Publisher.PublishAsync(new OrderPlaced(orderId), CancellationToken);

    private Task PublishForLaterAsync(IMessageContext context, OrderShipped message) => context.PublishAsync(message, SetDeliveryTime);

    private Task<Result<Quote>> RequestQuoteAsync(CancellationToken cancellationToken)
        => Requester.RequestAsync<QuoteRequest, Quote>(new QuoteRequest("sku-1"), cancellationToken);

    private ValueTask SetDeliveryTime(IPublishContext context)
    {
        context.SetDeliveryTime(_timeProvider.GetUtcNow() + Delay);
        return ValueTask.CompletedTask;
    }

    private async Task ShouldHaveNoFailedOrderAsync()
    {
        Harness.Published<Fault<OrderPlaced>>().ShouldBeEmpty();
        Harness.Consumed<OrderPlaced>().ShouldHaveSingleItem();
        (await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken)).ShouldBe(0);
    }

    public sealed record OrderPlaced(string OrderId);
    public sealed record OrderShipped(string OrderId);
    public sealed record OrderInvoiced(string OrderId);
    public sealed record QuoteRequest(string Sku);
    public sealed record Quote(decimal Price);

    public sealed class Script
    {
        public Func<IMessageContext<OrderPlaced>, Task> OnOrder { get; set; } = _ => Task.CompletedTask;

        public Func<IMessageContext<OrderShipped>, Task> OnShipped { get; set; } = _ => Task.CompletedTask;

        public Func<IMessageContext<QuoteRequest>, Task> OnQuote { get; set; } = _ => Task.CompletedTask;

        public ConcurrentQueue<string> Finished { get; } = new();
    }

    public sealed class OrderConsumer(Script script) : IConsumer<OrderPlaced>
    {
        public async Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
        {
            await script.OnOrder(messageContext);
            script.Finished.Enqueue($"order:{messageContext.Message.OrderId}");
        }
    }

    public sealed class ShipmentConsumer(Script script) : IConsumer<OrderShipped>
    {
        public async Task ConsumeAsync(IMessageContext<OrderShipped> messageContext, CancellationToken cancellationToken = default)
        {
            await script.OnShipped(messageContext);
            script.Finished.Enqueue($"shipment:{messageContext.Message.OrderId}");
        }
    }

    public sealed class QuoteConsumer(Script script) : IRequestConsumer<QuoteRequest, Quote>
    {
        public async Task<Quote> ConsumeAsync(IMessageContext<QuoteRequest> messageContext, CancellationToken cancellationToken = default)
        {
            await script.OnQuote(messageContext);
            script.Finished.Enqueue($"quote:{messageContext.Message.Sku}");
            return new Quote(1m);
        }
    }
}
