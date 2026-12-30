using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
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

public sealed class RabbitMqUnreadableBodyIntegrationTests(RabbitMqUnreadableBodyIntegrationTests.BrokerHostFixture fixture)
    : BaseUnitTestCase, IClassFixture<RabbitMqUnreadableBodyIntegrationTests.BrokerHostFixture>
{
    private const string PlainQueue = "unreadable-bodies";
    private const string SingleActiveConsumerQueue = "unreadable-bodies-single";

    // A message that stays unacknowledged holds its prefetch slot, so with more unreadable messages than this the next
    // message arrives only when they were rejected.
    private const ushort Prefetch = 3;

    [Theory]
    [InlineData(PlainQueue)]
    [InlineData(SingleActiveConsumerQueue)]
    public async Task MessagesWhoseConstructorThrowsAreDeadLetteredAndTheNextMessageIsConsumed(string queue)
    {
        // Arrange
        const int Unreadable = Prefetch + 2;
        var next = new Measurement(Guid.NewGuid(), 1);
        await using var scope = fixture.Services.CreateAsyncScope();
        var endpoint = await scope.ServiceProvider.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri($"queue:{queue}"), CancellationToken);

        // Act
        for (var sent = 0; sent < Unreadable; sent++)
        {
            await endpoint.SendAsync(Measurement.WithInvalidValue(), CancellationToken);
        }

        await endpoint.SendAsync(next, CancellationToken);
        var consumed = await fixture.Consumed.WaitForFirstAsync(queue, CancellationToken);
        var deadLettered = await fixture.WaitForDeadLettersAsync($"{queue}.Error", Unreadable, CancellationToken);

        // Assert
        consumed.ShouldBe(next.Id);
        deadLettered.ShouldBe((uint)Unreadable);
    }

    public sealed class BrokerHostFixture(IntegrationTestContainerHost containerHost) : IAsyncLifetime
    {
        private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

        private ITestContainer? _brokerScope;
        private IHost? _host;

        public IServiceProvider Services => _host?.Services
            ?? throw new InvalidOperationException("The fixture has not been initialized.");

        public ConsumedLog Consumed { get; } = new();

        public async ValueTask InitializeAsync()
        {
            var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
            await containerHost.EnsureStartedAsync(container);

            _brokerScope = ((ITestContainerScopeProvider)container).CreateScope($"unreadablebody_{Guid.NewGuid().ToString("N")[..8]}");
            await _brokerScope.InitializeAsync();
            var connectionSource = (ITestContainerWithConnectionString)_brokerScope;

            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration[$"ConnectionStrings:{connectionSource.ConnectionStringKey}"] = connectionSource.ConnectionString;
            builder.Services.AddSingleton(Consumed);
            builder.AddMessaging(messaging =>
            {
                messaging.ConfigureQueue(PlainQueue, queue =>
                {
                    queue.ConfigureQueue(definition => definition.PrefetchCount = Prefetch);
                    queue.AddConsumer<PlainQueueConsumer>();
                    queue.UseDeadLetterQueue();
                });
                messaging.ConfigureQueue(SingleActiveConsumerQueue, queue =>
                {
                    queue.ConfigureQueue(definition => definition.PrefetchCount = Prefetch);
                    queue.UseSingleActiveConsumer();
                    queue.AddConsumer<SingleActiveConsumerQueueConsumer>();
                    queue.UseDeadLetterQueue();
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

        public async Task<uint> WaitForDeadLettersAsync(string queue, uint expected, CancellationToken cancellationToken)
        {
            await using var channel = await Services.GetRequiredService<IConnection>().CreateChannelAsync(cancellationToken: cancellationToken);
            uint count = 0;
            await Polling.WaitAsync(
                TimeSpan.FromSeconds(15),
                async token =>
                {
                    count = await channel.MessageCountAsync(queue, token);
                    return count == expected
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.DeadLetter.Missing", $"The queue holds {count} messages."));
                },
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return count;
        }

        // The host starts the bus in the background, so a message sent before the bus has declared its queues would be lost.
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

    public sealed class ConsumedLog
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Guid>> _first = new();

        public void Record(string queue, Guid id) => First(queue).TrySetResult(id);

        public Task<Guid> WaitForFirstAsync(string queue, CancellationToken cancellationToken)
            => First(queue).Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

        private TaskCompletionSource<Guid> First(string queue)
            => _first.GetOrAdd(queue, static _ => new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public sealed class PlainQueueConsumer(ConsumedLog consumed) : IConsumer<Measurement>
    {
        public Task ConsumeAsync(IMessageContext<Measurement> messageContext, CancellationToken cancellationToken = default)
        {
            consumed.Record(PlainQueue, messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }

    public sealed class SingleActiveConsumerQueueConsumer(ConsumedLog consumed) : IConsumer<Measurement>
    {
        public Task ConsumeAsync(IMessageContext<Measurement> messageContext, CancellationToken cancellationToken = default)
        {
            consumed.Record(SingleActiveConsumerQueue, messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }

    public sealed record Measurement
    {
        public Guid Id { get; }

        public int Value { get; private init; }

        public Measurement(Guid id, int value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Id = id;
            Value = value;
        }

        public static Measurement WithInvalidValue() => new(Guid.NewGuid(), 0) { Value = -1 };
    }
}
