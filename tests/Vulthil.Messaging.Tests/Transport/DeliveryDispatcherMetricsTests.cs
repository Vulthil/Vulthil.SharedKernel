using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Tests.Transport;

/// <summary>
/// The counters are process-wide and other test classes dispatch at the same time, so every test here reads only the
/// measurements of this class's own consumers.
/// </summary>
public sealed class DeliveryDispatcherMetricsTests : BaseUnitTestCase<DeliveryDispatcher>
{
    private const string Consumed = "vulthil.messaging.consumed";
    private const string Retried = "vulthil.messaging.retried";
    private const string Faulted = "vulthil.messaging.faulted";

    private static readonly string _consumerPrefix = typeof(DeliveryDispatcherMetricsTests).FullName + "+";
    private static readonly string _orderConsumer = typeof(OrderConsumer).FullName + ":" + typeof(OrderPlaced).FullName;
    private static readonly string _otherConsumer = typeof(OtherConsumer).FullName + ":" + typeof(OrderPlaced).FullName;
    private static readonly string _priceConsumer = typeof(PriceConsumer).FullName + ":" + typeof(PriceRequest).FullName;
    private static readonly string _errorType = typeof(InvalidOperationException).FullName!;

    private readonly DeliveryHandlerFactory _handlerFactory = new();
    private readonly CancellationTokenSource _delivery = new();
    private readonly Script _script = new();
    private readonly List<Measurement> _measurements = [];
    private readonly MeterListener _listener = new();
    private readonly ServiceProvider _services;

    public DeliveryDispatcherMetricsTests()
    {
        _services = new ServiceCollection()
            .AddSingleton(_script)
            .AddSingleton<IMessageConfigurationProvider>(new MessagingOptions())
            .AddScoped<OrderConsumer>()
            .AddScoped<OtherConsumer>()
            .AddScoped<PriceConsumer>()
            .AddScoped<SkippedConsumer>()
            .AddScoped<IConsumeFilter<SkippedMessage>, SkipFilter>()
            .BuildServiceProvider();
        Use(_services.GetRequiredService<IServiceScopeFactory>());

        _listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == MessagingTelemetry.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(Record);
        _listener.Start();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _listener.Dispose();
        _delivery.Dispose();
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task EachConsumerThatCompletesIsCountedAsConsumed()
    {
        // Act
        await DispatchOrderAsync([OrderHandler(), OtherHandler()]);

        // Assert
        _measurements.ShouldBe([new(Consumed, _orderConsumer), new(Consumed, _otherConsumer)]);
    }

    [Fact]
    public async Task AFailedAttemptThatIsRetriedIsCountedAsRetriedWithItsErrorType()
    {
        // Arrange
        _script.Fail(attempts: 1);

        // Act
        await DispatchOrderAsync([OrderHandler(maxRetryCount: 2), OtherHandler()]);

        // Assert
        _measurements.ShouldBe([
            new(Consumed, _otherConsumer),
            new(Retried, _orderConsumer, _errorType),
            new(Consumed, _orderConsumer),
        ]);
    }

    [Fact]
    public async Task AFailedAttemptThatTheBrokerRedeliversLaterIsCountedAsRetriedOnce()
    {
        // Arrange
        _script.Fail(attempts: 1);

        // Act
        var outcome = await DispatchOrderAsync([OrderHandler(maxRetryCount: 1)], CreatePort(canRedeliverLater: true));
        await DispatchOrderAsync([OrderHandler(maxRetryCount: 1)], CreatePort(retryCount: outcome.RedeliveryRetryCount, canRedeliverLater: true));

        // Assert
        outcome.Settlement.ShouldBe(DeliverySettlement.RedeliverLater);
        _measurements.ShouldBe([new(Retried, _orderConsumer, _errorType), new(Consumed, _orderConsumer)]);
    }

    [Fact]
    public async Task AConsumerThatSpendsItsRetryBudgetIsCountedAsFaultedOnce()
    {
        // Arrange
        _script.Fail(attempts: 2);

        // Act
        await DispatchOrderAsync([OrderHandler(maxRetryCount: 1)]);

        // Assert
        _measurements.ShouldBe([new(Retried, _orderConsumer, _errorType), new(Faulted, _orderConsumer, _errorType)]);
    }

    [Fact]
    public async Task AConsumerWithoutARetryPolicyIsCountedAsFaultedOnItsFirstFailure()
    {
        // Arrange
        _script.Fail(attempts: 1);

        // Act
        await DispatchOrderAsync([OrderHandler()]);

        // Assert
        _measurements.ShouldBe([new(Faulted, _orderConsumer, _errorType)]);
    }

    [Fact]
    public async Task ARequestThatIsAnsweredIsCountedAsConsumed()
    {
        // Act
        await Target.DispatchAsync([PriceHandler()], new PriceRequest("sku-1"), CreatePort());

        // Assert
        _measurements.ShouldBe([new(Consumed, _priceConsumer)]);
    }

    [Fact]
    public async Task ARequestThatIsAnsweredWithAFaultIsCountedAsFaulted()
    {
        // Arrange
        _script.Fail(attempts: 1);

        // Act
        await Target.DispatchAsync([PriceHandler()], new PriceRequest("sku-1"), CreatePort());

        // Assert
        _measurements.ShouldBe([new(Faulted, _priceConsumer, _errorType)]);
    }

    [Fact]
    public async Task AMessageThatAFilterSkipsIsNotCounted()
    {
        // Arrange
        var handler = _handlerFactory.ForConsumer(typeof(SkippedConsumer), typeof(SkippedMessage), retryPolicy: null);

        // Act
        await Target.DispatchAsync([handler], new SkippedMessage(), CreatePort());

        // Assert
        _measurements.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAttemptThatTheEndOfTheDeliveryInterruptsIsNotCounted()
    {
        // Arrange
        _script.EndTheDelivery(_delivery);

        // Act
        var outcome = await DispatchOrderAsync([OrderHandler(maxRetryCount: 1)]);

        // Assert
        outcome.Settlement.ShouldBe(DeliverySettlement.Abandon);
        _measurements.ShouldBeEmpty();
    }

    private void Record(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        string? consumer = null;
        string? errorType = null;
        foreach (var tag in tags)
        {
            consumer = tag.Key == "vulthil.messaging.consumer" ? (string?)tag.Value : consumer;
            errorType = tag.Key == "error.type" ? (string?)tag.Value : errorType;
        }

        if (consumer?.StartsWith(_consumerPrefix, StringComparison.Ordinal) == true)
        {
            _measurements.Add(new(instrument.Name, consumer, errorType, measurement));
        }
    }

    private Task<DeliveryOutcome> DispatchOrderAsync(IReadOnlyCollection<DeliveryHandler> handlers, IDeliveryPort? port = null)
        => Target.DispatchAsync(handlers, new OrderPlaced("order-1"), port ?? CreatePort());

    private DeliveryDispatcherTests.FakePort CreatePort(int retryCount = 0, bool canRedeliverLater = false)
        => new(_delivery.Token) { RetryCount = retryCount, CanRedeliverLater = canRedeliverLater };

    private DeliveryHandler OrderHandler(int? maxRetryCount = null) => _handlerFactory.ForConsumer(
        typeof(OrderConsumer),
        typeof(OrderPlaced),
        maxRetryCount is { } count ? new RetryPolicyDefinition { MaxRetryCount = count } : null);

    private DeliveryHandler OtherHandler() => _handlerFactory.ForConsumer(typeof(OtherConsumer), typeof(OrderPlaced), retryPolicy: null);

    private DeliveryHandler PriceHandler() => _handlerFactory.ForRequestConsumer(typeof(PriceConsumer), typeof(PriceRequest), typeof(PriceQuote));

    public sealed record Measurement(string Counter, string Consumer, string? ErrorType = null, long Value = 1);

    public sealed record OrderPlaced(string Id);

    public sealed record PriceRequest(string Sku);

    public sealed record PriceQuote(decimal Price);

    public sealed record SkippedMessage;

    public sealed class Script
    {
        private CancellationTokenSource? _delivery;
        private int _failures;

        public void Fail(int attempts) => _failures = attempts;

        public void EndTheDelivery(CancellationTokenSource delivery) => _delivery = delivery;

        public async Task RunAsync()
        {
            if (_delivery is not null)
            {
                await _delivery.CancelAsync();
                throw new OperationCanceledException(_delivery.Token);
            }

            if (_failures-- > 0)
            {
                throw new InvalidOperationException("The attempt fails.");
            }
        }
    }

    public sealed class OrderConsumer(Script script) : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => script.RunAsync();
    }

    public sealed class OtherConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class PriceConsumer(Script script) : IRequestConsumer<PriceRequest, PriceQuote>
    {
        public async Task<PriceQuote> ConsumeAsync(IMessageContext<PriceRequest> messageContext, CancellationToken cancellationToken = default)
        {
            await script.RunAsync();
            return new PriceQuote(9.5m);
        }
    }

    public sealed class SkippedConsumer : IConsumer<SkippedMessage>
    {
        public Task ConsumeAsync(IMessageContext<SkippedMessage> messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class SkipFilter : IConsumeFilter<SkippedMessage>
    {
        public Task ConsumeAsync(IMessageContext<SkippedMessage> context, ConsumeDelegate<SkippedMessage> next) => Task.CompletedTask;
    }
}
