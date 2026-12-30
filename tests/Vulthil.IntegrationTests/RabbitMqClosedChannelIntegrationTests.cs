using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.RabbitMq;
using Vulthil.Results;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Runs a running bus against a real broker that closes the bus's consumer channel but not its connection: a consumer
/// publishes its fault on that channel, and the fault exchange does not exist. The queue then has no consumer until a
/// connection recovery, and the bus health check tells so. The failed message is not lost: it comes back after the recovery.
/// A host that stops while the channel is closed logs no error.
/// </summary>
public sealed class RabbitMqClosedChannelIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string QueueName = "closed-channel";
    private const string FaultExchangeName = "closed-channel-faults";
    private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";
    private const int ConsumerChannelClosedEventId = 1114;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task ABusWhoseConsumerChannelTheBrokerClosedIsUnhealthyUntilAConnectionRecoveryConsumesTheQueueAgain()
    {
        // Arrange
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);
        var virtualHost = $"closedchannel_{Guid.NewGuid().ToString("N")[..8]}";
        await using var scope = container.CreateScope(virtualHost);
        await scope.InitializeAsync();
        var broker = (ITestContainerWithConnectionString)scope;
        using var host = await StartBusAsync(broker);
        var received = host.Services.GetRequiredService<ReceivedProbes>();
        await DeleteTheFaultExchangeAsync(broker.ConnectionString);

        // Act
        await SendToTheQueueAsync(broker.ConnectionString, new Probe(1, Fails: true));
        var afterTheClose = await WaitForTheBusAsync(host, HealthStatus.Unhealthy);
        await CloseTheConnectionOfTheBusAsync(host, container.ManagementUri, virtualHost);
        var afterTheRecovery = await WaitForTheBusAsync(host, HealthStatus.Healthy);
        await SendToTheQueueAsync(broker.ConnectionString, new Probe(2, Fails: false));

        // Assert
        afterTheClose.Status.ShouldBe(HealthStatus.Unhealthy);
        afterTheClose.Description.ShouldNotBeNull().ShouldContain($"queue '{QueueName}' channel 0");
        afterTheRecovery.Status.ShouldBe(HealthStatus.Healthy);
        (await received.Handled.Task.WaitAsync(Patience, CancellationToken)).ShouldBe(2);
        (await received.FailedAgain.Task.WaitAsync(Patience, CancellationToken)).ShouldBe(1);
        await host.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ABusWhoseConsumerChannelTheBrokerClosedStopsWithoutAnErrorInTheLog()
    {
        // Arrange
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);
        await using var scope = container.CreateScope($"closedchannelstop_{Guid.NewGuid().ToString("N")[..8]}");
        await scope.InitializeAsync();
        var broker = (ITestContainerWithConnectionString)scope;
        using var logs = new ErrorLogs();
        using var host = await StartBusAsync(broker, logs);
        await DeleteTheFaultExchangeAsync(broker.ConnectionString);
        await SendToTheQueueAsync(broker.ConnectionString, new Probe(1, Fails: true));
        await WaitForTheClosedChannelErrorAsync(logs);
        var errorsBeforeTheStop = logs.Entries.Count;

        // Act
        await host.StopAsync(CancellationToken);

        // Assert
        logs.Entries.Skip(errorsBeforeTheStop).ShouldBeEmpty();
    }

    private static async Task<IHost> StartBusAsync(ITestContainerWithConnectionString broker, ILoggerProvider? logs = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Configuration[$"ConnectionStrings:{broker.ConnectionStringKey}"] = broker.ConnectionString;
        builder.Services.AddSingleton<ReceivedProbes>();
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureMessagingOptions(options => options.FaultExchangeName = FaultExchangeName);
            messaging.ConfigureQueue(QueueName, queue => queue.AddConsumer<ProbeConsumer>());
            messaging.UseRabbitMq(broker.ConnectionStringKey);
        });

        var host = builder.Build();
        await host.StartAsync(CancellationToken);
        (await WaitForTheBusAsync(host, HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy, "The RabbitMQ bus did not start.");
        return host;
    }

    /// <summary>
    /// Waits until the bus health check reports <paramref name="status"/>, and returns its last report.
    /// </summary>
    private static async Task<HealthReportEntry> WaitForTheBusAsync(IHost host, HealthStatus status)
    {
        var healthChecks = host.Services.GetRequiredService<HealthCheckService>();
        HealthReportEntry last = default;
        await Polling.WaitAsync(
            Patience,
            async cancellationToken =>
            {
                var report = await healthChecks.CheckHealthAsync(registration => registration.Name == BusHealthCheckName, cancellationToken);
                last = report.Entries[BusHealthCheckName];
                return last.Status == status
                    ? Result.Success()
                    : Result.Failure(Error.Failure("RabbitMq.Bus.Status", $"The RabbitMQ bus is {last.Status}."));
            },
            TimeSpan.FromMilliseconds(100),
            CancellationToken);

        return last;
    }

    /// <summary>
    /// Waits until the bus has logged that the broker closed its consumer channel.
    /// </summary>
    /// <remarks>
    /// An unhealthy bus does not tell that this error is in the log, because the worker reports the closed channel to the
    /// health check before it logs the error. The error is the last one before a stop: the failure of the consumer is
    /// logged before the fault publish that makes the broker close the channel.
    /// </remarks>
    private static async Task WaitForTheClosedChannelErrorAsync(ErrorLogs logs)
    {
        var logged = await Polling.WaitAsync(
            new PollingOptions(Patience) { TimerTick = TimeSpan.FromMilliseconds(100) },
            _ => Task.FromResult(logs.Entries.Any(error => error.EventId == ConsumerChannelClosedEventId)),
            CancellationToken);

        logged.IsSuccess.ShouldBeTrue("The bus did not log that the broker closed its consumer channel.");
    }

    private static async Task DeleteTheFaultExchangeAsync(string connectionString)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(CancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        await channel.ExchangeDeleteAsync(FaultExchangeName, cancellationToken: CancellationToken);
    }

    /// <remarks>
    /// The test sends on a connection of its own, because the bus can still recover its publish channels when its consumer
    /// channel is open again.
    /// </remarks>
    private static async Task SendToTheQueueAsync(string connectionString, Probe probe)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(CancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        var properties = new BasicProperties { Type = typeof(Probe).FullName };
        await channel.BasicPublishAsync(string.Empty, QueueName, mandatory: true, properties, JsonSerializer.SerializeToUtf8Bytes(probe), CancellationToken);
    }

    /// <summary>
    /// Closes the connections of the virtual host through the management API until the bus has lost its connection. The
    /// connections of the tests that run at the same time stay open.
    /// </summary>
    private static async Task CloseTheConnectionOfTheBusAsync(IHost host, Uri managementUri, string virtualHost)
    {
        var busConnection = host.Services.GetRequiredService<IConnection>();
        using var managementApi = ManagementApi.CreateClient(managementUri);
        var closed = await Polling.WaitAsync(
            Patience,
            async cancellationToken =>
            {
                var connections = await managementApi.GetFromJsonAsync<List<ListedConnection>>(new Uri($"api/vhosts/{virtualHost}/connections", UriKind.Relative), cancellationToken) ?? [];
                foreach (var connection in connections)
                {
                    using var response = await managementApi.DeleteAsync(new Uri($"api/connections/{Uri.EscapeDataString(connection.Name)}", UriKind.Relative), cancellationToken);
                    if (response.StatusCode != HttpStatusCode.NotFound)
                    {
                        response.EnsureSuccessStatusCode();
                    }
                }

                return busConnection.IsOpen
                    ? Result.Failure(Error.Failure("RabbitMq.Connection.Open", "The bus still has its connection."))
                    : Result.Success();
            },
            TimeSpan.FromMilliseconds(200),
            CancellationToken);

        closed.IsSuccess.ShouldBeTrue("The broker did not close the connection of the bus.");
    }

    private sealed record ListedConnection(string Name);

    private sealed record LoggedError(int EventId, string Text);

    /// <summary>
    /// Keeps every error that the host logs: its event id, and its text with its exception.
    /// </summary>
    private sealed class ErrorLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<LoggedError> _entries = new();

        public IReadOnlyList<LoggedError> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new ErrorLogger(_entries);

        public void Dispose()
        {
        }

        private sealed class ErrorLogger(ConcurrentQueue<LoggedError> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    entries.Enqueue(new LoggedError(eventId.Id, $"{formatter(state, exception)} {exception}"));
                }
            }
        }
    }

    public sealed record Probe(int Id, bool Fails);

    public sealed class ReceivedProbes
    {
        private int _failures;

        public TaskCompletionSource<int> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<int> FailedAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RecordFailure(int id)
        {
            if (Interlocked.Increment(ref _failures) == 2)
            {
                FailedAgain.TrySetResult(id);
            }
        }
    }

    public sealed class ProbeConsumer(ReceivedProbes received) : IConsumer<Probe>
    {
        public Task ConsumeAsync(IMessageContext<Probe> messageContext, CancellationToken cancellationToken = default)
        {
            if (messageContext.Message.Fails)
            {
                received.RecordFailure(messageContext.Message.Id);
                throw new InvalidOperationException("The consumer fails, so the worker publishes a fault.");
            }

            received.Handled.TrySetResult(messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }
}
