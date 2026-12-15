using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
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
/// Runs a running bus against a real broker that deletes the bus's queue: the consumers declare the queue again and
/// consume again, so a message published after that still arrives.
/// </summary>
public sealed class RabbitMqQueueDeletedIntegrationTests(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
{
    private const string QueueName = "deleted-queue";
    private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AQueueThatIsDeletedWhileTheBusRunsIsDeclaredAgainAndConsumedAgain()
    {
        // Arrange
        var container = containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();
        await containerHost.EnsureStartedAsync(container);
        await using var scope = container.CreateScope($"queuedeleted_{Guid.NewGuid().ToString("N")[..8]}");
        await scope.InitializeAsync();
        var broker = (ITestContainerWithConnectionString)scope;
        using var host = await StartBusAsync(broker);
        var received = host.Services.GetRequiredService<ReceivedProbes>();

        // Act
        await DeleteTheQueueAsync(broker.ConnectionString);
        var consumedAgain = await WaitForAConsumerOnTheQueueAsync(broker.ConnectionString);
        await host.Services.GetRequiredService<IPublisher>().PublishAsync(new Probe(1), cancellationToken: CancellationToken);

        // Assert
        consumedAgain.ShouldBeTrue("No consumer consumes the queue again.");
        (await received.First.Task.WaitAsync(Patience, CancellationToken)).ShouldBe(1);
        await host.StopAsync(CancellationToken);
    }

    private static async Task<IHost> StartBusAsync(ITestContainerWithConnectionString broker)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{broker.ConnectionStringKey}"] = broker.ConnectionString;
        builder.Services.AddSingleton<ReceivedProbes>();
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureQueue(QueueName, queue => queue.AddConsumer<ProbeConsumer>());
            messaging.UseRabbitMq(broker.ConnectionStringKey);
        });

        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var healthChecks = host.Services.GetRequiredService<HealthCheckService>();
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
        return host;
    }

    private static async Task DeleteTheQueueAsync(string connectionString)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(CancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        await channel.QueueDeleteAsync(QueueName, cancellationToken: CancellationToken);
    }

    /// <remarks>
    /// A passive declare of a queue that does not exist closes its channel, so every attempt opens a new one.
    /// </remarks>
    private static async Task<bool> WaitForAConsumerOnTheQueueAsync(string connectionString)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(CancellationToken);
        var consumed = await Polling.WaitAsync(
            Patience,
            async cancellationToken =>
            {
                await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
                try
                {
                    var queue = await channel.QueueDeclarePassiveAsync(QueueName, cancellationToken);
                    return queue.ConsumerCount > 0
                        ? Result.Success()
                        : Result.Failure(Error.Failure("RabbitMq.Queue.NoConsumer", "The queue has no consumer yet."));
                }
                catch (OperationInterruptedException)
                {
                    return Result.Failure(Error.Failure("RabbitMq.Queue.Missing", "The queue does not exist yet."));
                }
            },
            TimeSpan.FromMilliseconds(100),
            CancellationToken);

        return consumed.IsSuccess;
    }

    public sealed record Probe(int Id);

    public sealed class ReceivedProbes
    {
        public TaskCompletionSource<int> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ProbeConsumer(ReceivedProbes received) : IConsumer<Probe>
    {
        public Task ConsumeAsync(IMessageContext<Probe> messageContext, CancellationToken cancellationToken = default)
        {
            received.First.TrySetResult(messageContext.Message.Id);
            return Task.CompletedTask;
        }
    }
}
