using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.RabbitMq;
using Vulthil.Results;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Runs the re-create of a changed queue against a real broker: a queue or a queue exchange that exists with other
/// settings is consumed as it is, then re-created once every consumer runs the new settings and the queue is idle, and
/// no message is lost on the way.
/// </summary>
public sealed class RabbitMqRecreateChangedQueueIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string QueueName = "recreate-queue";
    private const string HoldingQueueName = $"{QueueName}.Recreate";
    private const string BackoffQueueName = $"{QueueName}.Recreate.Backoff";
    private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";
    private const int QueueSettingsRefusedEventId = 1514;
    private const int QueueDrainStartedEventId = 1520;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SeveralChecks = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static void ConsumeFromAClassicQueue(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue
            .ConfigureQueue(definition => definition.IsQuorum = false)
            .AddConsumer<ProbeConsumer>());

    private static void ConsumeFromAQuorumQueue(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue.AddConsumer<ProbeConsumer>());

    [Fact]
    public async Task AClassicQueueIsRecreatedAsAQuorumQueueAndKeepsEveryMessage()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        await broker.SendProbesAsync(string.Empty, QueueName, [1, 2, 3], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        var recreated = await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken);
        await replica.PublishAsync([4, 5], CancellationToken);

        // Assert
        recreated.ShouldBeTrue("The queue was not re-created as a quorum queue.");
        (await received.WaitForAsync([1, 2, 3, 4, 5], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task TheQueueIsNotRecreatedWhileAnOldVersionConsumesIt()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await using var oldVersion = await StartReplicaAsync(broker, ConsumeFromAClassicQueue, new ReceivedProbes(), recreateChangedQueues: false);
        await using var newVersion = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, new ReceivedProbes(), recreateChangedQueues: true);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var typeWhileBothRun = await broker.GetQueueTypeAsync(CancellationToken);
        await oldVersion.DisposeAsync();

        // Assert
        typeWhileBothRun.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken))
            .ShouldBeTrue("The queue was not re-created after the old version stopped.");
    }

    [Fact]
    public async Task AQueueAndAnExchangeThatAnotherLibraryMadeAreRecreated()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await broker.DeclareForeignTopologyAsync(CancellationToken);
        await broker.SendProbesAsync(string.Empty, QueueName, [1, 2], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        var queueRecreated = await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken);
        await replica.PublishAsync([3, 4], CancellationToken);

        // Assert
        queueRecreated.ShouldBeTrue("The queue was not re-created as a quorum queue.");
        (await broker.GetExchangeTypeAsync(CancellationToken)).ShouldBe(ExchangeType.Fanout);
        (await received.WaitForAsync([1, 2, 3, 4], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
    }

    [Fact]
    public async Task AHoldingQueueThatAStoppedRunLeftIsEmptiedIntoTheQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAQuorumQueue);
        await broker.DeclareHoldingQueueAsync(CancellationToken);
        await broker.SendProbesAsync(string.Empty, HoldingQueueName, [1, 2], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);

        // Assert
        (await received.WaitForAsync([1, 2], Patience, CancellationToken)).ShouldBeTrue("The held messages did not arrive.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task TheQueueIsNotRecreatedWhileAConsumerHandlesAMessage()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var typeWhileHandling = await broker.GetQueueTypeAsync(CancellationToken);
        received.Gate.SetResult();

        // Assert
        typeWhileHandling.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken))
            .ShouldBeTrue("The queue was not re-created after the consumer handled the message.");
        (await received.WaitForAsync([1], Patience, CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task ABusyQueueIsDrainedAndRecreatedAndKeepsTheMessagesPublishedDuringTheDrain()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);
        (await broker.WaitForQueueAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The drain did not start.");

        // Act
        await replica.PublishAsync([2, 3], CancellationToken);
        received.Gate.SetResult();

        // Assert
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken)).ShouldBeTrue("The busy queue was not re-created.");
        (await received.WaitForAsync([1, 2, 3], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task ABusyQueueIsNotDrainedWhileABackoffOnTheBrokerRunsButIsRecreatedOnceIdle()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        await broker.DeclareDrainBackoffAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var logs = new CapturedLogs();
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true, logs);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var drainedDuringTheBackoff = logs.Contains(QueueDrainStartedEventId);
        var typeDuringTheBackoff = await broker.GetQueueTypeAsync(CancellationToken);
        received.Gate.SetResult();

        // Assert
        drainedDuringTheBackoff.ShouldBeFalse("The bus drained the queue during the back-off.");
        typeDuringTheBackoff.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken)).ShouldBeTrue("The queue was not re-created once it was idle.");
        (await broker.WaitForQueueToGoAsync(BackoffQueueName, Patience, CancellationToken)).ShouldBeTrue("The back-off was not deleted after the re-create.");
        (await received.WaitForAsync([1], Patience, CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task AChangedQueueIsExplainedWithTheBrokersReasonWhenTheBusDoesNotRecreateIt()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        using var logs = new CapturedLogs();

        // Act
        using var host = await StartHostAsync(broker, ConsumeFromAQuorumQueue, new ReceivedProbes(), recreateChangedQueues: false, logs);
        var explained = await logs.WaitForAsync(QueueSettingsRefusedEventId, Patience, CancellationToken);
        await host.StopAsync(CancellationToken);

        // Assert
        explained.ShouldNotBeNull("The refused queue was not explained.");
        explained.ShouldContain($"queue '{QueueName}'");
        explained.ShouldContain("PRECONDITION_FAILED");
        explained.ShouldContain("RecreateChangedQueues");
    }

    private async Task<BrokerScope> StartBrokerAsync()
    {
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);

        var virtualHost = $"recreate_{Guid.NewGuid().ToString("N")[..8]}";
        var scope = container.CreateScope(virtualHost);
        await scope.InitializeAsync();
        return new BrokerScope(container, scope, virtualHost);
    }

    private static async Task StartAndStopReplicaAsync(BrokerScope broker, Action<IMessagingConfigurator> configure)
    {
        var replica = await StartReplicaAsync(broker, configure, new ReceivedProbes(), recreateChangedQueues: false);
        await replica.DisposeAsync();
    }

    private static async Task<Replica> StartReplicaAsync(
        BrokerScope broker,
        Action<IMessagingConfigurator> configure,
        ReceivedProbes received,
        bool recreateChangedQueues,
        CapturedLogs? logs = null)
    {
        var host = await StartHostAsync(broker, configure, received, recreateChangedQueues, logs);
        await WaitForTheBusAsync(host.Services.GetRequiredService<HealthCheckService>());
        return new Replica(host);
    }

    private static async Task<IHost> StartHostAsync(
        BrokerScope broker,
        Action<IMessagingConfigurator> configure,
        ReceivedProbes received,
        bool recreateChangedQueues,
        CapturedLogs? logs)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{broker.ConnectionStringKey}"] = broker.ConnectionString;
        builder.Services.AddSingleton(received);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.AddMessaging(messaging =>
        {
            configure(messaging);
            messaging.UseRabbitMq(broker.ConnectionStringKey, configureTransport: options =>
            {
                options.RecreateChangedQueues = recreateChangedQueues;
                options.ManagementUri = broker.ManagementUri;
                options.TopologyCheckInterval = CheckInterval;
            });
        });

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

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

    /// <summary>
    /// One virtual host on the shared broker, with the AMQP and management API access that the tests use to look at the
    /// queue and to stand in for clients that are not the bus.
    /// </summary>
    private sealed class BrokerScope(IMessageBrokerTestContainer container, ITestContainer scope, string virtualHost) : IAsyncDisposable
    {
        private readonly HttpClient _managementApi = CreateManagementApi(container.ManagementUri);

        public string ConnectionStringKey => ((ITestContainerWithConnectionString)scope).ConnectionStringKey;

        public string ConnectionString => ((ITestContainerWithConnectionString)scope).ConnectionString;

        public Uri ManagementUri => container.ManagementUri;

        public async Task<string?> GetQueueTypeAsync(CancellationToken cancellationToken)
        {
            using var queue = await GetJsonAsync($"api/queues/{Uri.EscapeDataString(virtualHost)}/{QueueName}", cancellationToken);
            return queue is not null
                && queue.RootElement.TryGetProperty("arguments", out var arguments)
                && arguments.ValueKind == JsonValueKind.Object
                && arguments.TryGetProperty("x-queue-type", out var type)
                ? type.GetString()
                : null;
        }

        public async Task<string?> GetExchangeTypeAsync(CancellationToken cancellationToken)
        {
            using var exchange = await GetJsonAsync($"api/exchanges/{Uri.EscapeDataString(virtualHost)}/{QueueName}", cancellationToken);
            return exchange?.RootElement.GetProperty("type").GetString();
        }

        public async Task<bool> QueueExistsAsync(string queue, CancellationToken cancellationToken)
        {
            using var listed = await GetJsonAsync($"api/queues/{Uri.EscapeDataString(virtualHost)}/{Uri.EscapeDataString(queue)}", cancellationToken);
            return listed is not null;
        }

        public async Task<bool> WaitForQueueTypeAsync(string expected, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var reached = await Polling.WaitAsync(
                timeout,
                async token => await GetQueueTypeAsync(token) is var type && type == expected
                    ? Result.Success()
                    : Result.Failure(Error.Failure("RabbitMq.Queue.Type", $"The queue type is '{type}'.")),
                TimeSpan.FromMilliseconds(250),
                cancellationToken);

            return reached.IsSuccess;
        }

        public async Task<bool> WaitForQueueAsync(string queue, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var exists = await Polling.WaitAsync(
                timeout,
                async token => await QueueExistsAsync(queue, token)
                    ? Result.Success()
                    : Result.Failure(Error.Failure("RabbitMq.Queue.Missing", $"Queue '{queue}' does not exist.")),
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return exists.IsSuccess;
        }

        public async Task<bool> WaitForQueueToGoAsync(string queue, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var gone = await Polling.WaitAsync(
                timeout,
                async token => await QueueExistsAsync(queue, token)
                    ? Result.Failure(Error.Failure("RabbitMq.Queue.Exists", $"Queue '{queue}' still exists."))
                    : Result.Success(),
                TimeSpan.FromMilliseconds(250),
                cancellationToken);

            return gone.IsSuccess;
        }

        /// <summary>
        /// Declares the queue and its exchange as another library might have: a classic queue behind a topic exchange
        /// of the same name.
        /// </summary>
        public async Task DeclareForeignTopologyAsync(CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.ExchangeDeclareAsync(QueueName, ExchangeType.Topic, durable: true, cancellationToken: cancellationToken);
            await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: cancellationToken);
            await channel.QueueBindAsync(QueueName, QueueName, "#", cancellationToken: cancellationToken);
        }

        public async Task DeclareHoldingQueueAsync(CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.QueueDeclareAsync(
                HoldingQueueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" },
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Declares the back-off that the bus leaves after a drain that did not end in time, as another process would.
        /// </summary>
        public async Task DeclareDrainBackoffAsync(DateTimeOffset retryAt, CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.QueueDeclareAsync(
                BackoffQueueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-expires"] = (long)TimeSpan.FromHours(2).TotalMilliseconds,
                    ["failed-drains"] = 1,
                    ["drain-retry-at"] = retryAt.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Publishes probes the way the bus does, with the message type in the type property, from a client that is not
        /// the bus.
        /// </summary>
        public async Task SendProbesAsync(string exchange, string routingKey, IReadOnlyList<int> ids, CancellationToken cancellationToken)
        {
            var options = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(options, cancellationToken);
            foreach (var id in ids)
            {
                var properties = new BasicProperties { Type = typeof(Probe).FullName, Persistent = true, Headers = new Dictionary<string, object?>() };
                await channel.BasicPublishAsync(exchange, routingKey, mandatory: true, properties, JsonSerializer.SerializeToUtf8Bytes(new Probe(id)), cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _managementApi.Dispose();
            await scope.DisposeAsync();
        }

        private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
        {
            using var response = await _managementApi.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }

        private Task<IConnection> CreateConnectionAsync(CancellationToken cancellationToken) =>
            new ConnectionFactory { Uri = new Uri(ConnectionString) }.CreateConnectionAsync(cancellationToken);

        private static HttpClient CreateManagementApi(Uri managementUri)
        {
            var client = new HttpClient { BaseAddress = managementUri };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("guest:guest")));
            return client;
        }
    }

    /// <summary>
    /// One host that consumes the queue. Disposing it stops the host with a bound, so a stop that hangs fails the test
    /// instead of keeping the test process alive. A test can stop it early, so a second dispose does nothing.
    /// </summary>
    private sealed class Replica(IHost host) : IAsyncDisposable
    {
        private int _disposed;

        public async Task PublishAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
        {
            var publisher = host.Services.GetRequiredService<IPublisher>();
            foreach (var id in ids)
            {
                await publisher.PublishAsync(new Probe(id), cancellationToken: cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StopAsync(stopTimeout.Token);
            host.Dispose();
        }
    }

    /// <summary>
    /// Keeps the text of every log entry of the host by its event id.
    /// </summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<(int EventId, string Message)> _entries = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

        public bool Contains(int eventId) => _entries.Any(entry => entry.EventId == eventId);

        public async Task<string?> WaitForAsync(int eventId, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await Polling.WaitAsync(
                timeout,
                _ => Task.FromResult(_entries.Any(entry => entry.EventId == eventId)
                    ? Result.Success()
                    : Result.Failure(Error.Failure("Logs.Missing", $"No log entry with event id {eventId}."))),
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return _entries.FirstOrDefault(entry => entry.EventId == eventId).Message;
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<(int EventId, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((eventId.Id, formatter(state, exception)));
        }
    }

    public sealed record Probe(int Id);

    public sealed class ReceivedProbes
    {
        private readonly ConcurrentDictionary<int, byte> _ids = new();

        public TaskCompletionSource? Gate { get; init; }

        public TaskCompletionSource Handling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Add(int id) => _ids.TryAdd(id, 0);

        public async Task<bool> WaitForAsync(IReadOnlyCollection<int> expected, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var reached = await Polling.WaitAsync(
                timeout,
                _ => Task.FromResult(expected.All(_ids.ContainsKey)
                    ? Result.Success()
                    : Result.Failure(Error.Failure("Probes.Missing", $"Received {string.Join(", ", _ids.Keys.Order())}."))),
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return reached.IsSuccess;
        }
    }

    public sealed class ProbeConsumer(ReceivedProbes received) : IConsumer<Probe>
    {
        public async Task ConsumeAsync(IMessageContext<Probe> messageContext, CancellationToken cancellationToken = default)
        {
            received.Handling.TrySetResult();
            if (received.Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            received.Add(messageContext.Message.Id);
        }
    }
}
