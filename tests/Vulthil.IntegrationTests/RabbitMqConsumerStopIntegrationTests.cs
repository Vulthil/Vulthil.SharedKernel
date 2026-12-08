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

/// <summary>
/// Stops a replica on a real RabbitMQ broker while one of its handlers still runs, the way a rolling deploy does, and
/// checks what the broker does with the queue: a single active consumer queue goes to the next replica only after the
/// handler finished, in order and without duplicates, and a normal queue keeps the deliveries that did not start.
/// </summary>
public sealed class RabbitMqConsumerStopIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string QueueName = "consumer-stop";
    private const string FirstReplica = "first";
    private const string SecondReplica = "second";
    private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(1, true, 1)]
    [InlineData(3, true, 1)]
    [InlineData(1, false, 1)]
    [InlineData(3, false, 1)]
    [InlineData(3, true, 2)]
    public async Task AStoppingReplicaHandsASingleActiveConsumerQueueToTheNextReplicaInOrder(int prefetchCount, bool quorum, int channelCount)
    {
        // Arrange
        const int messageCount = 10;
        const string key = "orders";
        var log = new ProcessingLog();
        var gate = new ProcessingGate(FirstReplica, new StopProbe(key, 3));
        await using var broker = await StartBrokerScopeAsync();
        void Configure(IMessagingConfigurator messaging) => messaging.ConfigureQueue(QueueName, queue =>
        {
            queue.Subscribe<StopProbe>();
            queue.AddConsumer<GatedConsumer>();
            queue.UseSingleActiveConsumer();
            queue.ConfigureQueue(definition =>
            {
                definition.PrefetchCount = (ushort)prefetchCount;
                definition.ChannelCount = (ushort)channelCount;
                definition.IsQuorum = quorum;
            });
        });
        await using var first = await StartReplicaAsync(FirstReplica, broker, log, gate, Configure);
        await using var second = await StartReplicaAsync(SecondReplica, broker, log, gate, Configure);
        await first.PublishAsync(Enumerable.Range(1, messageCount).Select(sequence => new StopProbe(key, sequence)), CancellationToken);
        await gate.Entered.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var secondProcessedWhileHeld = await StopWhileHeldAsync(first, gate, log, CancellationToken);
        await log.WaitForAsync(messageCount, Patience, CancellationToken);
        await second.WaitForEmptyQueueAsync(CancellationToken);

        // Assert
        secondProcessedWhileHeld.ShouldBeFalse();
        log.Sequences(key).ShouldBe(Enumerable.Range(1, messageCount));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoppingReplicaHandsAPartitionedQueueToTheNextReplicaInOrderForEachKey(bool quorum)
    {
        // Arrange
        const int messagesPerKey = 6;
        string[] keys = ["alpha", "bravo", "charlie"];
        var log = new ProcessingLog();
        var gate = new ProcessingGate(FirstReplica, new StopProbe("alpha", 2));
        await using var broker = await StartBrokerScopeAsync();
        void Configure(IMessagingConfigurator messaging)
        {
            messaging.UsePartitioner<StopProbe>(4, context => context.Message.Key);
            messaging.ConfigureQueue(QueueName, queue =>
            {
                queue.Subscribe<StopProbe>();
                queue.AddConsumer<GatedConsumer>();
                queue.ConfigureQueue(definition =>
                {
                    definition.PrefetchCount = 3;
                    definition.IsQuorum = quorum;
                });
            });
        }
        await using var first = await StartReplicaAsync(FirstReplica, broker, log, gate, Configure);
        await using var second = await StartReplicaAsync(SecondReplica, broker, log, gate, Configure);
        var probes = Enumerable.Range(1, messagesPerKey).SelectMany(sequence => keys.Select(key => new StopProbe(key, sequence)));
        await first.PublishAsync(probes, CancellationToken);
        await gate.Entered.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var secondProcessedWhileHeld = await StopWhileHeldAsync(first, gate, log, CancellationToken);
        await log.WaitForAsync(messagesPerKey * keys.Length, Patience, CancellationToken);
        await second.WaitForEmptyQueueAsync(CancellationToken);

        // Assert
        secondProcessedWhileHeld.ShouldBeFalse();
        foreach (var key in keys)
        {
            log.Sequences(key).ShouldBe(Enumerable.Range(1, messagesPerKey), key);
        }
    }

    [Fact]
    public async Task AStoppingReplicaFinishesTheMessageInProgressOnANormalQueueAndLeavesTheOthersInTheQueue()
    {
        // Arrange
        var log = new ProcessingLog();
        var held = new StopProbe("orders", 1);
        var gate = new ProcessingGate(FirstReplica, held);
        await using var broker = await StartBrokerScopeAsync();
        await using var replica = await StartReplicaAsync(FirstReplica, broker, log, gate, messaging => messaging.ConfigureQueue(QueueName, queue =>
        {
            queue.Subscribe<StopProbe>();
            queue.AddConsumer<GatedConsumer>();
            queue.ConfigureQueue(definition => definition.PrefetchCount = 3);
        }));
        await replica.PublishAsync(Enumerable.Range(1, 3).Select(sequence => new StopProbe("orders", sequence)), CancellationToken);
        await gate.Entered.Task.WaitAsync(Patience, CancellationToken);

        // Act
        var stop = replica.Host.StopAsync(CancellationToken);
        await Task.Delay(QuietPeriod, CancellationToken);
        gate.Released.TrySetResult();
        await stop.WaitAsync(Patience, CancellationToken);
        var leftInTheQueue = await replica.WaitForReadyMessagesAsync(2, CancellationToken);

        // Assert
        log.Entries.ShouldHaveSingleItem().ShouldBe(new Processed(FirstReplica, held));
        leftInTheQueue.ShouldBeTrue();
    }

    /// <summary>
    /// Starts to stop <paramref name="replica"/> while its handler waits at the gate, opens the gate as soon as the
    /// other replica processes a message or after the quiet period, and waits for the stop. Returns whether the other
    /// replica processed a message while the handler still waited. The gate never waits forever, because a stop that
    /// closes the channel under a running handler can wait for that handler.
    /// </summary>
    private static async Task<bool> StopWhileHeldAsync(Replica replica, ProcessingGate gate, ProcessingLog log, CancellationToken cancellationToken)
    {
        var stop = replica.Host.StopAsync(cancellationToken);
        await Task.WhenAny(log.SecondReplicaProcessed, Task.Delay(QuietPeriod, cancellationToken));
        var secondProcessedWhileHeld = log.SecondReplicaProcessed.IsCompleted;
        gate.Released.TrySetResult();
        await stop.WaitAsync(Patience, cancellationToken);
        return secondProcessedWhileHeld;
    }

    private async Task<ITestContainer> StartBrokerScopeAsync()
    {
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);

        var scope = ((ITestContainerScopeProvider)container).CreateScope($"consumerstop_{Guid.NewGuid().ToString("N")[..8]}");
        await scope.InitializeAsync();
        return scope;
    }

    private static async Task<Replica> StartReplicaAsync(
        string name,
        ITestContainer broker,
        ProcessingLog log,
        ProcessingGate gate,
        Action<IMessagingConfigurator> configure)
    {
        var connectionSource = (ITestContainerWithConnectionString)broker;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{connectionSource.ConnectionStringKey}"] = connectionSource.ConnectionString;
        builder.Services.AddSingleton(new ReplicaName(name));
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton(gate);
        builder.AddMessaging(messaging =>
        {
            configure(messaging);
            messaging.UseRabbitMq(connectionSource.ConnectionStringKey);
        });

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await WaitForTheBusAsync(host.Services.GetRequiredService<HealthCheckService>());
        return new Replica(host);
    }

    /// <summary>
    /// Waits until the bus reports ready, so the replica that starts first is the active consumer and a publish is not
    /// sent before the queue exists.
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

    /// <summary>
    /// One host that consumes the shared queue. Disposing it stops the host with a bound, so a stop that hangs fails
    /// the test instead of keeping the test process alive.
    /// </summary>
    public sealed class Replica(IHost host) : IAsyncDisposable
    {
        public IHost Host { get; } = host;

        public async Task PublishAsync(IEnumerable<StopProbe> probes, CancellationToken cancellationToken)
        {
            await using var scope = Host.Services.CreateAsyncScope();
            var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
            foreach (var probe in probes)
            {
                await publisher.PublishAsync(probe, cancellationToken);
            }
        }

        public async Task<bool> WaitForReadyMessagesAsync(uint count, CancellationToken cancellationToken)
        {
            var connection = Host.Services.GetRequiredService<IConnection>();
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            var reached = await Polling.WaitAsync(
                Patience,
                async token =>
                {
                    var queue = await channel.QueueDeclarePassiveAsync(QueueName, token);
                    return queue.MessageCount == count
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.Queue.Count", $"The queue holds {queue.MessageCount} ready message(s)."));
                },
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            return reached.IsSuccess;
        }

        /// <summary>
        /// Waits until the queue holds no ready message, and then a little longer, so a delivery that the stopped
        /// replica returned to the queue after it processed it shows up as a duplicate in the log.
        /// </summary>
        public async Task WaitForEmptyQueueAsync(CancellationToken cancellationToken)
        {
            (await WaitForReadyMessagesAsync(0, cancellationToken)).ShouldBeTrue("The queue still holds messages.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Host.StopAsync(stopTimeout.Token);
            Host.Dispose();
        }
    }

    public sealed record ReplicaName(string Value);

    public sealed record StopProbe(string Key, int Sequence);

    public sealed record Processed(string Replica, StopProbe Probe);

    /// <summary>
    /// Holds one message on one replica until the test opens the gate.
    /// </summary>
    public sealed class ProcessingGate(string replica, StopProbe held)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Holds(string replicaName, StopProbe probe) => replicaName == replica && probe == held;
    }

    /// <summary>
    /// Records every message a handler finished, in the order the handlers finished, across both replicas.
    /// </summary>
    public sealed class ProcessingLog
    {
        private readonly Lock _entriesLock = new();
        private readonly List<Processed> _entries = [];
        private readonly TaskCompletionSource _secondReplicaProcessed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SecondReplicaProcessed => _secondReplicaProcessed.Task;

        public IReadOnlyList<Processed> Entries
        {
            get
            {
                lock (_entriesLock)
                {
                    return [.. _entries];
                }
            }
        }

        public void Record(string replica, StopProbe probe)
        {
            lock (_entriesLock)
            {
                _entries.Add(new Processed(replica, probe));
            }

            if (replica == SecondReplica)
            {
                _secondReplicaProcessed.TrySetResult();
            }
        }

        public IEnumerable<int> Sequences(string key) =>
            Entries.Where(entry => entry.Probe.Key == key).Select(entry => entry.Probe.Sequence);

        public async Task WaitForAsync(int distinctMessages, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var reached = await Polling.WaitAsync(
                timeout,
                _ => Task.FromResult(Entries.Select(entry => entry.Probe).Distinct().Count() >= distinctMessages
                    ? Result.Success()
                    : Result.Failure(Error.Failure("Processing.Count", "Not every message was processed yet."))),
                TimeSpan.FromMilliseconds(100),
                cancellationToken);

            reached.IsSuccess.ShouldBeTrue($"Not all {distinctMessages} messages were processed: {string.Join(", ", Entries)}");
        }
    }

    public sealed class GatedConsumer(ReplicaName replica, ProcessingGate gate, ProcessingLog log) : IConsumer<StopProbe>
    {
        public async Task ConsumeAsync(IMessageContext<StopProbe> messageContext, CancellationToken cancellationToken = default)
        {
            if (gate.Holds(replica.Value, messageContext.Message))
            {
                gate.Entered.TrySetResult();
                await gate.Released.Task.WaitAsync(cancellationToken);
            }

            log.Record(replica.Value, messageContext.Message);
        }
    }
}
