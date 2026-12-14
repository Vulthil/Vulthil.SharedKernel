using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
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
/// Runs the stale binding removal against a real broker: a binding into a queue that the code no longer declares goes
/// away once every consumer of the queue runs the new topology, and stays while an old version or a foreign consumer
/// still consumes the queue.
/// </summary>
public sealed class RabbitMqStaleBindingIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string QueueName = "stale-bindings";
    private const string ForeignExchange = "legacy/orders";
    private const string ForeignRoutingKey = "orders.#/eu";
    private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

    private static readonly string OldExchange = typeof(OldProbe).FullName!;
    private static readonly string KeptExchange = typeof(KeptProbe).FullName!;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SeveralChecks = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static void ConsumeOldAndKept(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue.AddConsumer<OldProbeConsumer>().AddConsumer<KeptProbeConsumer>());

    private static void ConsumeKept(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue.AddConsumer<KeptProbeConsumer>());

    private static void ConsumeOldAndKeptWithOneActiveConsumer(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue
            .ConfigureQueue(definition => definition.SingleActiveConsumer = true)
            .AddConsumer<OldProbeConsumer>()
            .AddConsumer<KeptProbeConsumer>());

    private static void ConsumeKeptWithOneActiveConsumer(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue
            .ConfigureQueue(definition => definition.SingleActiveConsumer = true)
            .AddConsumer<KeptProbeConsumer>());

    [Fact]
    public async Task ABindingThatTheCodeNoLongerDeclaresIsRemovedAndItsMessagesNoLongerReachTheQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeOldAndKept);
        await broker.BindForeignExchangeAsync(CancellationToken);

        // Act
        await using (var replica = await StartReplicaAsync(broker, ConsumeKept, removeStaleBindings: true))
        {
            (await broker.WaitForBindingSourcesAsync([KeptExchange], Patience, CancellationToken))
                .ShouldBeTrue("The stale bindings were not removed.");
        }

        // Assert
        await broker.PublishAsync(OldExchange, CancellationToken);
        await broker.PublishAsync(ForeignExchange, CancellationToken);
        await broker.PublishAsync(KeptExchange, CancellationToken);
        (await broker.WaitForReadyMessagesAsync(1, Patience, CancellationToken)).ShouldBeTrue("The queue did not receive exactly the kept message.");
        (await broker.GetQueueBindingSourcesAsync(CancellationToken)).ShouldBe([string.Empty, QueueName], ignoreOrder: true);
    }

    [Fact]
    public async Task NothingIsRemovedWhileAnotherTopologyConsumesTheQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        var oldVersion = await StartReplicaAsync(broker, ConsumeOldAndKept, removeStaleBindings: true);
        await using var newVersion = await StartReplicaAsync(broker, ConsumeKept, removeStaleBindings: true);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var sourcesWhileBothRun = await broker.GetExchangeBindingSourcesAsync(CancellationToken);
        await oldVersion.DisposeAsync();

        // Assert
        sourcesWhileBothRun.ShouldBe([OldExchange, KeptExchange], ignoreOrder: true);
        (await broker.WaitForBindingSourcesAsync([KeptExchange], Patience, CancellationToken))
            .ShouldBeTrue("The stale binding was not removed after the old version stopped.");
    }

    [Fact]
    public async Task NothingIsRemovedWhileAForeignConsumerConsumesTheQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeOldAndKept);
        var foreignConsumer = await broker.ConsumeAsync(CancellationToken);
        await using var replica = await StartReplicaAsync(broker, ConsumeKept, removeStaleBindings: true);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var sourcesWhileForeignConsumes = await broker.GetExchangeBindingSourcesAsync(CancellationToken);
        await foreignConsumer.DisposeAsync();

        // Assert
        sourcesWhileForeignConsumes.ShouldBe([OldExchange, KeptExchange], ignoreOrder: true);
        (await broker.WaitForBindingSourcesAsync([KeptExchange], Patience, CancellationToken))
            .ShouldBeTrue("The stale binding was not removed after the foreign consumer left.");
    }

    [Fact]
    public async Task ReplicasOfTheSameTopologyRemoveTheStaleBindingFromASingleActiveConsumerQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeOldAndKeptWithOneActiveConsumer);

        // Act
        await using var active = await StartReplicaAsync(broker, ConsumeKeptWithOneActiveConsumer, removeStaleBindings: true);
        await using var waiting = await StartReplicaAsync(broker, ConsumeKeptWithOneActiveConsumer, removeStaleBindings: true);

        // Assert
        (await broker.WaitForBindingSourcesAsync([KeptExchange], Patience, CancellationToken))
            .ShouldBeTrue("The stale binding was not removed.");
    }

    [Fact]
    public async Task AnAmqpUserWithOnlyTheManagementTagRemovesStaleBindings()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        var connectionString = await broker.CreateManagementUserAsync();
        await StartAndStopReplicaAsync(broker, ConsumeOldAndKept, connectionString);

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeKept, removeStaleBindings: true, connectionString);

        // Assert
        (await broker.WaitForBindingSourcesAsync([KeptExchange], Patience, CancellationToken))
            .ShouldBeTrue("The stale binding was not removed.");
    }

    private async Task<BrokerScope> StartBrokerAsync()
    {
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);

        var virtualHost = $"stalebindings_{Guid.NewGuid().ToString("N")[..8]}";
        var scope = container.CreateScope(virtualHost);
        await scope.InitializeAsync();
        return new BrokerScope(container, scope, virtualHost);
    }

    private static async Task StartAndStopReplicaAsync(BrokerScope broker, Action<IMessagingConfigurator> configure, string? connectionString = null)
    {
        var replica = await StartReplicaAsync(broker, configure, removeStaleBindings: false, connectionString);
        await replica.DisposeAsync();
    }

    private static async Task<Replica> StartReplicaAsync(
        BrokerScope broker,
        Action<IMessagingConfigurator> configure,
        bool removeStaleBindings,
        string? connectionString = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{broker.ConnectionStringKey}"] = connectionString ?? broker.ConnectionString;
        builder.AddMessaging(messaging =>
        {
            configure(messaging);
            messaging.UseRabbitMq(broker.ConnectionStringKey, configureTransport: options =>
            {
                options.RemoveStaleBindings = removeStaleBindings;
                options.ManagementUri = broker.ManagementUri;
                options.StaleBindingCheckInterval = CheckInterval;
            });
        });

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await WaitForTheBusAsync(host.Services.GetRequiredService<HealthCheckService>());
        return new Replica(host);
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
    /// queue's bindings and to stand in for clients that are not the bus.
    /// </summary>
    private sealed class BrokerScope(IMessageBrokerTestContainer container, ITestContainer scope, string virtualHost) : IAsyncDisposable
    {
        private readonly HttpClient _managementApi = CreateManagementApi(container.ManagementUri);
        private readonly List<string> _users = [];

        public string ConnectionStringKey => ((ITestContainerWithConnectionString)scope).ConnectionStringKey;

        public string ConnectionString => ((ITestContainerWithConnectionString)scope).ConnectionString;

        public Uri ManagementUri => container.ManagementUri;

        public Task<IReadOnlyList<string>> GetExchangeBindingSourcesAsync(CancellationToken cancellationToken) =>
            GetBindingSourcesAsync($"api/exchanges/{Uri.EscapeDataString(virtualHost)}/{QueueName}/bindings/destination", "exchange", cancellationToken);

        public Task<IReadOnlyList<string>> GetQueueBindingSourcesAsync(CancellationToken cancellationToken) =>
            GetBindingSourcesAsync($"api/queues/{Uri.EscapeDataString(virtualHost)}/{QueueName}/bindings", "queue", cancellationToken);

        public async Task<bool> WaitForBindingSourcesAsync(IReadOnlyCollection<string> expected, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var reached = await Polling.WaitAsync(
                timeout,
                async token =>
                {
                    var sources = await GetExchangeBindingSourcesAsync(token);
                    return sources.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal))
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.Bindings", $"The queue is bound from {string.Join(", ", sources)}."));
                },
                TimeSpan.FromMilliseconds(250),
                cancellationToken);

            return reached.IsSuccess;
        }

        public async Task BindForeignExchangeAsync(CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.ExchangeDeclareAsync(ForeignExchange, ExchangeType.Topic, durable: true, cancellationToken: cancellationToken);
            await channel.ExchangeBindAsync(QueueName, ForeignExchange, ForeignRoutingKey, cancellationToken: cancellationToken);
        }

        public async Task PublishAsync(string exchange, CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.BasicPublishAsync(exchange, "orders.created/eu", "{}"u8.ToArray(), cancellationToken);
        }

        public async Task<bool> WaitForReadyMessagesAsync(uint count, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await using var connection = await CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            var reached = await Polling.WaitAsync(
                timeout,
                async token =>
                {
                    var queue = await channel.QueueDeclarePassiveAsync(QueueName, token);
                    return queue.MessageCount == count
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.Queue.Count", $"The queue holds {queue.MessageCount} ready message(s)."));
                },
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return reached.IsSuccess && (await channel.QueueDeclarePassiveAsync(QueueName, cancellationToken)).MessageCount == count;
        }

        /// <summary>
        /// Starts a consumer with a tag that the broker generates, as a client that is not the bus does.
        /// </summary>
        public async Task<IAsyncDisposable> ConsumeAsync(CancellationToken cancellationToken)
        {
            var connection = await CreateConnectionAsync(cancellationToken);
            var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await channel.BasicConsumeAsync(QueueName, autoAck: false, new AsyncEventingBasicConsumer(channel), cancellationToken);
            return new ForeignConsumer(connection, channel);
        }

        /// <summary>
        /// Creates a broker user with only the <c>management</c> tag and full rights on this virtual host, and returns
        /// the AMQP connection string that logs in as that user.
        /// </summary>
        public async Task<string> CreateManagementUserAsync()
        {
            var user = $"sweeper_{Guid.NewGuid().ToString("N")[..8]}";
            const string password = "sweeper-password";
            await container.RunBrokerCommandAsync("add_user", user, password);
            _users.Add(user);
            await container.RunBrokerCommandAsync("set_user_tags", user, "management");
            await container.RunBrokerCommandAsync("set_permissions", "-p", virtualHost, user, ".*", ".*", ".*");

            return new UriBuilder(ConnectionString) { UserName = user, Password = password }.Uri.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            _managementApi.Dispose();
            foreach (var user in _users)
            {
                await container.RunBrokerCommandAsync("delete_user", user);
            }

            await scope.DisposeAsync();
        }

        /// <remarks>
        /// LavinMQ also lists the bindings to the queue under the exchange of the same name, so only the bindings to
        /// the asked destination type count.
        /// </remarks>
        private async Task<IReadOnlyList<string>> GetBindingSourcesAsync(string path, string destinationType, CancellationToken cancellationToken)
        {
            var bindings = await _managementApi.GetFromJsonAsync<List<ListedBinding>>(new Uri(path, UriKind.Relative), cancellationToken) ?? [];
            return [.. bindings.Where(binding => binding.DestinationType == destinationType).Select(binding => binding.Source)];
        }

        private Task<IConnection> CreateConnectionAsync(CancellationToken cancellationToken) =>
            new ConnectionFactory { Uri = new Uri(ConnectionString) }.CreateConnectionAsync(cancellationToken);

        private static HttpClient CreateManagementApi(Uri managementUri)
        {
            var client = new HttpClient { BaseAddress = managementUri };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("guest:guest")));
            return client;
        }

        private sealed record ListedBinding(
            [property: JsonPropertyName("source")] string Source,
            [property: JsonPropertyName("destination_type")] string DestinationType);

        private sealed class ForeignConsumer(IConnection connection, IChannel channel) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await channel.DisposeAsync();
                await connection.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// One host that consumes the queue. Disposing it stops the host with a bound, so a stop that hangs fails the test
    /// instead of keeping the test process alive.
    /// </summary>
    private sealed class Replica(IHost host) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StopAsync(stopTimeout.Token);
            host.Dispose();
        }
    }

    public sealed record OldProbe(int Id);

    public sealed record KeptProbe(int Id);

    public sealed class OldProbeConsumer : IConsumer<OldProbe>
    {
        public Task ConsumeAsync(IMessageContext<OldProbe> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    public sealed class KeptProbeConsumer : IConsumer<KeptProbe>
    {
        public Task ConsumeAsync(IMessageContext<KeptProbe> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
