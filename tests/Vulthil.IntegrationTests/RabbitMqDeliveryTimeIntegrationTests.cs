using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.RabbitMq;
using Vulthil.Results;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Publishes and sends messages with a delivery time to a real broker. RabbitMQ holds them in a quorum queue until that
/// time and delivers them at once from a classic queue; a broker that cannot hold them never gets them.
/// </summary>
public sealed class RabbitMqDeliveryTimeIntegrationTests(RabbitMqDeliveryTimeIntegrationTests.BrokerHostFixture fixture)
    : BaseUnitTestCase, IClassFixture<RabbitMqDeliveryTimeIntegrationTests.BrokerHostFixture>
{
    private const string BrokerHoldsNoMessages = "The broker does not hold a message until its delivery time.";
    private const string BrokerHoldsMessages = "The broker holds a message until its delivery time.";
    private const int DeliveredBeforeDeliveryTimeEventId = 1115;

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    // The broker's clock decides when a message is due, and it can differ a little from the clock of the test.
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task APublishedMessageWaitsInTheBrokerUntilItsDeliveryTimeAndAMessageWithoutOnePassesIt()
    {
        // Arrange
        Assert.SkipUnless(fixture.BrokerHoldsMessagesForLater, BrokerHoldsNoMessages);
        var delayed = new TimedProbe(Guid.NewGuid());
        var direct = new TimedProbe(Guid.NewGuid());
        var deliveryTime = DateTimeOffset.UtcNow + Delay;

        // Act
        await fixture.PublishAsync(delayed, deliveryTime, CancellationToken);
        await fixture.PublishAsync(direct, deliveryTime: null, CancellationToken);
        var directReceivedAt = await fixture.Receipts.WaitForAsync(direct.Id, Patience, CancellationToken);
        var delayedReceivedAt = await fixture.Receipts.WaitForAsync(delayed.Id, Patience, CancellationToken);

        // Assert
        directReceivedAt.ShouldBeLessThan(delayedReceivedAt);
        delayedReceivedAt.ShouldBeGreaterThan(deliveryTime - ClockTolerance);
    }

    [Fact]
    public async Task ASentMessageWaitsInTheBrokerUntilItsDeliveryTime()
    {
        // Arrange
        Assert.SkipUnless(fixture.BrokerHoldsMessagesForLater, BrokerHoldsNoMessages);
        var probe = new TimedProbe(Guid.NewGuid());
        var deliveryTime = DateTimeOffset.UtcNow + Delay;

        // Act
        await fixture.SendAsync(BrokerHostFixture.QuorumQueueName, probe, deliveryTime, CancellationToken);
        var receivedAt = await fixture.Receipts.WaitForAsync(probe.Id, Patience, CancellationToken);

        // Assert
        receivedAt.ShouldBeGreaterThan(deliveryTime - ClockTolerance);
    }

    [Fact]
    public async Task AMessageWhoseDeliveryTimeIsOverIsDeliveredAtOnce()
    {
        // Arrange
        Assert.SkipUnless(fixture.BrokerHoldsMessagesForLater, BrokerHoldsNoMessages);
        var probe = new TimedProbe(Guid.NewGuid());

        // Act
        await fixture.PublishAsync(probe, DateTimeOffset.UtcNow.AddDays(-1), CancellationToken);

        // Assert
        await fixture.Receipts.WaitForAsync(probe.Id, Patience, CancellationToken);
    }

    [Fact]
    public async Task AClassicQueueDeliversTheMessageAtOnceWithAWarningAndItsRetryWaitsOnlyForTheRetryDelay()
    {
        // Arrange
        Assert.SkipUnless(fixture.BrokerHoldsMessagesForLater, BrokerHoldsNoMessages);
        var probe = new FailOnceProbe(Guid.NewGuid());

        // Act
        await fixture.SendAsync(BrokerHostFixture.ClassicQueueName, probe, DateTimeOffset.UtcNow.AddHours(1), CancellationToken);
        await fixture.Receipts.WaitForAsync(probe.Id, Patience, CancellationToken);

        // Assert
        fixture.Logs.Count(DeliveredBeforeDeliveryTimeEventId).ShouldBe(1);
    }

    [Fact]
    public async Task ABrokerThatWouldDeliverTheMessageAtOnceNeverGetsIt()
    {
        // Arrange
        Assert.SkipWhen(fixture.BrokerHoldsMessagesForLater, BrokerHoldsMessages);
        var probe = new TimedProbe(Guid.NewGuid());
        var deliveryTime = DateTimeOffset.UtcNow + Delay;

        // Act
        var publishRefusal = await Should.ThrowAsync<NotSupportedException>(() => fixture.PublishAsync(probe, deliveryTime, CancellationToken));
        await Should.ThrowAsync<NotSupportedException>(() => fixture.SendAsync(BrokerHostFixture.QuorumQueueName, probe, deliveryTime, CancellationToken));
        var next = new TimedProbe(Guid.NewGuid());
        await fixture.PublishAsync(next, deliveryTime: null, CancellationToken);
        await fixture.Receipts.WaitForAsync(next.Id, Patience, CancellationToken);

        // Assert
        publishRefusal.Message.ShouldContain("LavinMQ");
        fixture.Receipts.WasReceived(probe.Id).ShouldBeFalse();
    }

    /// <summary>
    /// Boots a minimal generic host with the real RabbitMQ transport against its own virtual host on the shared broker,
    /// with one quorum queue and one classic queue.
    /// </summary>
    public sealed class BrokerHostFixture(IntegrationTestContainerHost containerHost) : IAsyncLifetime
    {
        public const string QuorumQueueName = "delivery-time-quorum";
        public const string ClassicQueueName = "delivery-time-classic";

        private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

        private ITestContainer? _brokerScope;
        private IHost? _host;

        public bool BrokerHoldsMessagesForLater { get; private set; }

        public ReceiptLog Receipts { get; } = new();

        public CountingLogs Logs { get; } = new();

        private IServiceProvider Services => _host?.Services
            ?? throw new InvalidOperationException("The fixture has not been initialized.");

        public async ValueTask InitializeAsync()
        {
            var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
            await containerHost.EnsureStartedAsync(container);
            BrokerHoldsMessagesForLater = container.HoldsMessagesForLater;

            _brokerScope = container.CreateScope($"deliverytime_{Guid.NewGuid().ToString("N")[..8]}");
            await _brokerScope.InitializeAsync();
            var connectionSource = (ITestContainerWithConnectionString)_brokerScope;

            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration[$"ConnectionStrings:{connectionSource.ConnectionStringKey}"] = connectionSource.ConnectionString;
            builder.Logging.AddProvider(Logs);
            builder.Services.AddSingleton(Receipts);
            builder.AddMessaging(messaging =>
            {
                messaging.ConfigureQueue(QuorumQueueName, queue => queue.AddConsumer<TimedConsumer>());
                messaging.ConfigureQueue(ClassicQueueName, queue =>
                {
                    queue.ConfigureQueue(definition => definition.IsQuorum = false);
                    queue.AddConsumer<FailOnceConsumer>();
                    queue.UseRetry(retry => retry.Exponential(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
                });
                messaging.UseRabbitMq(connectionSource.ConnectionStringKey);
            });

            _host = builder.Build();
            await _host.StartAsync();
            await WaitForTheBusAsync(_host.Services.GetRequiredService<HealthCheckService>());
        }

        public async ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);

            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }

            await (_brokerScope?.DisposeAsync() ?? ValueTask.CompletedTask);
        }

        public async Task PublishAsync<TMessage>(TMessage message, DateTimeOffset? deliveryTime, CancellationToken cancellationToken)
            where TMessage : notnull
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPublisher>()
                .PublishAsync(message, context => SetDeliveryTime(context, deliveryTime), cancellationToken);
        }

        public async Task SendAsync<TMessage>(string queue, TMessage message, DateTimeOffset? deliveryTime, CancellationToken cancellationToken)
            where TMessage : notnull
        {
            await using var scope = Services.CreateAsyncScope();
            var endpoint = await scope.ServiceProvider.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri($"queue:{queue}"), cancellationToken);
            await endpoint.SendAsync(message, context => SetDeliveryTime(context, deliveryTime), cancellationToken);
        }

        private static ValueTask SetDeliveryTime(IPublishContext context, DateTimeOffset? deliveryTime)
        {
            if (deliveryTime is { } time)
            {
                context.SetDeliveryTime(time);
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Waits until the bus reports ready. The host starts the bus in the background and publishing does not wait
        /// for it, so a publish sent before the bus has declared its exchanges and queues would be lost.
        /// </summary>
        private static async Task WaitForTheBusAsync(HealthCheckService healthChecks)
        {
            var started = await Polling.WaitAsync(
                TimeSpan.FromSeconds(60),
                async cancellationToken =>
                {
                    var report = await healthChecks.CheckHealthAsync(registration => registration.Name == BusHealthCheckName, cancellationToken);
                    return report.Status == HealthStatus.Healthy
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.Bus.Starting", "The RabbitMQ bus has not finished starting."));
                },
                TimeSpan.FromMilliseconds(200),
                TestContext.Current.CancellationToken);

            started.IsSuccess.ShouldBeTrue("The RabbitMQ bus did not start.");
        }
    }

    /// <summary>
    /// Records when each message was consumed and completes a waiter with that time.
    /// </summary>
    public sealed class ReceiptLog
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<DateTimeOffset>> _receipts = new();
        private readonly ConcurrentDictionary<Guid, byte> _failed = new();

        public void Record(Guid messageId) => Receipt(messageId).TrySetResult(DateTimeOffset.UtcNow);

        public bool TryFailOnce(Guid messageId) => _failed.TryAdd(messageId, 0);

        public bool WasReceived(Guid messageId) => Receipt(messageId).Task.IsCompleted;

        public Task<DateTimeOffset> WaitForAsync(Guid messageId, TimeSpan timeout, CancellationToken cancellationToken) =>
            Receipt(messageId).Task.WaitAsync(timeout, cancellationToken);

        private TaskCompletionSource<DateTimeOffset> Receipt(Guid messageId) =>
            _receipts.GetOrAdd(messageId, static _ => new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    /// <summary>
    /// Counts the log entries of the host by their event id.
    /// </summary>
    public sealed class CountingLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<int> _eventIds = new();

        public int Count(int eventId) => _eventIds.Count(logged => logged == eventId);

        public ILogger CreateLogger(string categoryName) => new CountingLogger(_eventIds);

        public void Dispose()
        {
        }

        private sealed class CountingLogger(ConcurrentQueue<int> eventIds) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => eventIds.Enqueue(eventId.Id);
        }
    }

    public sealed record TimedProbe(Guid Id);

    public sealed record FailOnceProbe(Guid Id);

    public sealed class TimedConsumer(ReceiptLog receipts) : IConsumer<TimedProbe>
    {
        public Task ConsumeAsync(IMessageContext<TimedProbe> messageContext, CancellationToken cancellationToken = default)
        {
            receipts.Record(messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }

    public sealed class FailOnceConsumer(ReceiptLog receipts) : IConsumer<FailOnceProbe>
    {
        public Task ConsumeAsync(IMessageContext<FailOnceProbe> messageContext, CancellationToken cancellationToken = default)
        {
            if (receipts.TryFailOnce(messageContext.Message.Id))
            {
                throw new InvalidOperationException("The first attempt at each message fails.");
            }

            receipts.Record(messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }
}
