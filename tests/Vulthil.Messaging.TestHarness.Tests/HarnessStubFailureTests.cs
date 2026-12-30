using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

/// <summary>
/// Pins what a <see cref="ITestHarness.Handle{TMessage}"/> stub that throws does to a delivery: nothing, as an observer on
/// a broker, because the call that delivers the message throws the exception only after the delivery is complete.
/// </summary>
public sealed class HarnessStubFailureTests : BaseUnitTestCase
{
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);

    private readonly IHost _host;
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly OrderProbe _probe = new();

    private ITestHarness Harness => _host.Services.GetRequiredService<ITestHarness>();
    private IPublisher Publisher => _host.Services.GetRequiredService<IPublisher>();
    private ISendEndpointProvider SendEndpointProvider => _host.Services.GetRequiredService<ISendEndpointProvider>();
    private IDeadLetterReplayer Replayer => _host.Services.GetRequiredService<IDeadLetterReplayer>();

    public HarnessStubFailureTests()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue("orders", queue =>
            {
                queue.AddConsumer<BillingConsumer>();
                queue.AddConsumer<StockConsumer>(consumer => consumer.UseRetry(retry => retry.Immediate(1)));
                queue.UseDeadLetterQueue();
            });
            messaging.ConfigureQueue("shipping", queue => queue.AddConsumer<ShippingConsumer>());
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(_probe);
        _host = builder.Build();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _host.Dispose();
        _probe.Dispose();
        return base.DisposeAsyncCore();
    }

    [Fact]
    public async Task APublishRunsEveryConsumerAndStubAndKeepsTheDeadLetterBeforeItThrowsWhatTheFaultStubThrew()
    {
        // Arrange
        Harness.Handle<Fault<OrderPlaced>>(context => throw new InvalidOperationException(context.Message.ExceptionMessage));
        Harness.Handle<OrderPlaced>(context => _probe.RecordAsync("stub", context));

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["billing", "stock"]);
        _probe.Runs.ShouldBe(["billing:A-1", "stock:A-1", "stock:A-1", "shipping:A-1", "stub:A-1"]);
        Harness.Published<Fault<OrderPlaced>>().Select(fault => fault.Message.ExceptionMessage).ShouldBe(["billing", "stock"]);
        Harness.Consumed<OrderPlaced>().ShouldHaveSingleItem();
        (await ReplayWithoutFailuresAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ASendKeepsTheDeadLetterAndRunsTheStubsBeforeItThrowsWhatTheFaultStubThrew()
    {
        // Arrange
        Harness.Handle<Fault<OrderPlaced>>(context => throw new InvalidOperationException(context.Message.ExceptionMessage));
        Harness.Handle<OrderPlaced>(context => _probe.RecordAsync("stub", context));
        var endpoint = await SendEndpointProvider.GetSendEndpointAsync(new Uri("queue:orders"), CancellationToken);

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => endpoint.SendAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["billing", "stock"]);
        _probe.Runs.ShouldBe(["billing:A-1", "stock:A-1", "stock:A-1", "stub:A-1"]);
        (await ReplayWithoutFailuresAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ASingleExceptionOfAFaultStubIsThrownItselfWithTheStackOfTheStub()
    {
        // Arrange
        _probe.Failing.Remove("stock");
        var failure = new InvalidOperationException("assertion");
        Harness.Handle<Fault<OrderPlaced>>(_ => ThrowFromTheStub(failure));

        // Act
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(failure);
        thrown.StackTrace.ShouldNotBeNull().ShouldContain(nameof(ThrowFromTheStub));
        _probe.Runs.ShouldBe(["billing:A-1", "stock:A-1", "shipping:A-1"]);
    }

    [Fact]
    public async Task AFaultStubThatThrowsDoesNotStopTheRetryOfAnotherConsumer()
    {
        // Arrange
        _probe.FailsOnlyOnce = "stock";
        Harness.Handle<Fault<OrderPlaced>>(_ => throw new InvalidOperationException("assertion"));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() => Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        _probe.Runs.ShouldBe(["billing:A-1", "stock:A-1", "stock:A-1", "shipping:A-1"]);
        Harness.Consumed<OrderPlaced>().Count.ShouldBe(2);
        Harness.Published<Fault<OrderPlaced>>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task EveryStubOfAMessageRunsAlsoWhenTheFirstOneThrows()
    {
        // Arrange
        _probe.Failing.Clear();
        Harness.Handle<OrderPlaced>(_ => throw new InvalidOperationException("first"));
        Harness.Handle<OrderPlaced>(context => _probe.RecordAsync("second", context));
        Harness.Handle<OrderPlaced>(_ => throw new ArgumentException("third"));

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["first", "third"]);
        _probe.Runs.ShouldContain("second:A-1");
    }

    [Fact]
    public async Task AReplayDeliversEveryMessageAndKeepsEachOneThatFailsAgainOnceBeforeItThrowsWhatTheFaultStubThrew()
    {
        // Arrange
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);
        await Publisher.PublishAsync(new OrderPlaced("A-2"), CancellationToken);
        _probe.Failing.Remove("stock");
        _probe.Runs.Clear();
        Harness.Handle<Fault<OrderPlaced>>(context => throw new InvalidOperationException(context.Message.Message.OrderId));

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => Replayer.ReplayAsync("orders", cancellationToken: CancellationToken));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["A-1", "A-2"]);
        _probe.Runs.ShouldBe(["billing:A-1", "stock:A-1", "billing:A-2", "stock:A-2"]);
        (await ReplayWithoutFailuresAsync()).ShouldBe(2);
        (await ReplayWithoutFailuresAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ADelayedDeliveryIsCompleteBeforeTheNextWaitThrowsWhatTheFaultStubThrew()
    {
        // Arrange
        Harness.Handle<Fault<OrderPlaced>>(context => throw new InvalidOperationException($"{context.Message.ExceptionMessage}:{context.Message.Message.OrderId}"));
        await PublishForLaterAsync(new OrderPlaced("A-1"));
        await PublishForLaterAsync(new OrderPlaced("A-2"));
        _timeProvider.Advance(Delay);

        // Act
        var thrown = await Should.ThrowAsync<AggregateException>(() => Harness.WaitForDueMessagesAsync(CancellationToken));

        // Assert
        thrown.InnerExceptions.Select(exception => exception.Message).ShouldBe(["billing:A-1", "stock:A-1", "billing:A-2", "stock:A-2"]);
        _probe.Runs.ShouldContain("shipping:A-1");
        _probe.Runs.ShouldContain("shipping:A-2");
        (await ReplayWithoutFailuresAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task AnOperationCanceledExceptionOfTheFaultStubItselfIsThrownAfterTheDeliveryLikeAnyOtherException()
    {
        // Arrange
        _probe.Failing.Remove("stock");
        var failure = new OperationCanceledException("a timeout of its own");
        Harness.Handle<Fault<OrderPlaced>>(_ => throw failure);

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken));

        // Assert
        thrown.ShouldBeSameAs(failure);
        _probe.Runs.ShouldContain("shipping:A-1");
        (await ReplayWithoutFailuresAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ATokenThatIsCanceledDuringAFaultStubEndsThePublish()
    {
        // Arrange
        Harness.Handle<Fault<OrderPlaced>>(CancelTheDeliveryAsync);

        // Act
        var thrown = await Should.ThrowAsync<OperationCanceledException>(() => Publisher.PublishAsync(new OrderPlaced("A-1"), _probe.Delivery.Token));

        // Assert
        thrown.CancellationToken.ShouldBe(_probe.Delivery.Token);
        _probe.Runs.ShouldNotContain("shipping:A-1");
    }

    [Fact]
    public async Task ATokenThatIsCanceledDuringAFaultStubEndsTheReplayAndKeepsEachMessageOnce()
    {
        // Arrange
        _probe.Failing.Remove("stock");
        await Publisher.PublishAsync(new OrderPlaced("A-1"), CancellationToken);
        await Publisher.PublishAsync(new OrderPlaced("A-2"), CancellationToken);
        _probe.Runs.Clear();
        Harness.Handle<Fault<OrderPlaced>>(CancelTheDeliveryAsync);

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => Replayer.ReplayAsync("orders", cancellationToken: _probe.Delivery.Token));

        // Assert
        _probe.Runs.ShouldNotContain("billing:A-2");
        (await ReplayWithoutFailuresAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task ATokenThatEndsTheDeliveryAfterAStubThrewKeepsTheExceptionOfTheStubAsTheInnerException()
    {
        // Arrange
        _probe.Failing.Remove("stock");
        var failure = new InvalidOperationException("assertion");
        Harness.Handle<Fault<OrderPlaced>>(_ => throw failure);
        Harness.Handle<OrderPlaced>(CancelTheDeliveryAsync);

        // Act
        var thrown = await Record.ExceptionAsync(() => Publisher.PublishAsync(new OrderPlaced("A-1"), _probe.Delivery.Token));

        // Assert
        var canceled = thrown.ShouldBeOfType<OperationCanceledException>();
        canceled.InnerException.ShouldBeSameAs(failure);
        canceled.CancellationToken.ShouldBe(_probe.Delivery.Token);
    }

    private static Task ThrowFromTheStub(Exception exception) => throw exception;

    private async Task CancelTheDeliveryAsync(IMessageContext context)
    {
        await _probe.Delivery.CancelAsync();
        context.CancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<int> ReplayWithoutFailuresAsync()
    {
        _probe.Failing.Clear();
        return await Replayer.ReplayAsync("orders", cancellationToken: CancellationToken);
    }

    private Task PublishForLaterAsync(OrderPlaced message) => Publisher.PublishAsync(message, context =>
    {
        context.SetDeliveryTime(_timeProvider.GetUtcNow() + Delay);
        return ValueTask.CompletedTask;
    }, CancellationToken);

    public sealed record OrderPlaced(string OrderId);

    public sealed class OrderProbe : IDisposable
    {
        public Collection<string> Runs { get; } = [];

        public HashSet<string> Failing { get; } = ["billing", "stock"];

        public string? FailsOnlyOnce { get; set; }

        public CancellationTokenSource Delivery { get; } = new();

        public Task RecordAsync(string observer, IMessageContext<OrderPlaced> context)
        {
            Runs.Add($"{observer}:{context.Message.OrderId}");
            var recovers = observer == FailsOnlyOnce && context.RetryCount > 0;
            return Failing.Contains(observer) && !recovers ? throw new InvalidOperationException(observer) : Task.CompletedTask;
        }

        public void Dispose() => Delivery.Dispose();
    }

    public sealed class BillingConsumer(OrderProbe probe) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => probe.RecordAsync("billing", messageContext);
    }

    public sealed class StockConsumer(OrderProbe probe) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => probe.RecordAsync("stock", messageContext);
    }

    public sealed class ShippingConsumer(OrderProbe probe) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => probe.RecordAsync("shipping", messageContext);
    }
}
