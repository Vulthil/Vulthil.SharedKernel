using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Vulthil.Extensions.Testing;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Inbox;
using Vulthil.Messaging.Inbox.EntityFrameworkCore;
using Vulthil.Messaging.Inbox.Relational;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq;
using Vulthil.Results;
using Vulthil.SharedKernel.Infrastructure;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Replays dead-lettered messages through a real broker: a message that fails again comes back and can be replayed again,
/// every consumer of the queue runs unless the inbox recorded that it completed the message, a shared dead-letter queue
/// keeps the messages of the other queue however often it is searched, and a message keeps its identity, its routing key
/// and its type.
/// </summary>
/// <remarks>
/// Every queue here retries once through the delayed retry queue, so each dead-lettered message carries the retry headers
/// that a replay must remove. Each test has its own queues, because the count of a dead-letter queue is part of what it
/// asserts.
/// </remarks>
public sealed class RabbitMqDeadLetterReplayIntegrationTests(RabbitMqDeadLetterReplayIntegrationTests.BrokerHostFixture fixture)
    : BaseUnitTestCase, IClassFixture<RabbitMqDeadLetterReplayIntegrationTests.BrokerHostFixture>
{
    private const string FailsAgainQueue = "replay-fails-again";
    private const string WithoutInboxQueue = "replay-without-inbox";
    private const string WithInboxQueue = "replay-with-inbox";
    private const string InvoicesQueue = "replay-invoices";
    private const string ShipmentsQueue = "replay-shipments";
    private const string SharedDeadLetterQueue = "replay-shared.Error";
    private const string UnknownTypeQueue = "replay-unknown-type";
    private const string WithoutTypeQueue = "replay-without-type";

    private const string Steady = "steady";
    private const string Switched = "switched";

    private ConsumerLog Log => fixture.Log;

    [Fact]
    public async Task AMessageThatFailsAgainComesBackWithAFullRetryBudgetAndTheNextReplayDeliversIt()
    {
        // Arrange
        var message = new FailsAgain(Guid.NewGuid());
        Log.Break(message.Id);
        await PublishAsync(message);
        await fixture.WaitForDeadLettersAsync($"{FailsAgainQueue}.Error", 1, CancellationToken);

        // Act
        var firstReplay = await ReplayAsync(FailsAgainQueue);
        await Log.WaitForRunsAsync(message.Id, Switched, 4, CancellationToken);
        await fixture.WaitForDeadLettersAsync($"{FailsAgainQueue}.Error", 1, CancellationToken);
        Log.Repair(message.Id);
        var secondReplay = await ReplayAsync(FailsAgainQueue);
        await Log.WaitForRunsAsync(message.Id, Switched, 5, CancellationToken);

        // Assert
        firstReplay.ShouldBe(1);
        secondReplay.ShouldBe(1);
        var runs = Log.Runs(message.Id, Switched);
        runs.Select(run => run.RetryCount).ShouldBe([0, 1, 0, 1, 0]);
        runs.Select(run => run.MessageId).Distinct().ShouldHaveSingleItem().ShouldNotBeNullOrEmpty();
        (await ReplayAsync(FailsAgainQueue)).ShouldBe(0);
    }

    [Fact]
    public async Task WithoutTheInboxAReplayAlsoRunsTheConsumerThatCompletedTheMessage()
    {
        // Arrange
        var message = new WithoutInbox(Guid.NewGuid());
        Log.Break(message.Id);
        await PublishAsync(message);
        await fixture.WaitForDeadLettersAsync($"{WithoutInboxQueue}.Error", 1, CancellationToken);
        Log.Repair(message.Id);

        // Act
        var replayed = await ReplayAsync(WithoutInboxQueue);
        await Log.WaitForRunsAsync(message.Id, Switched, 3, CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        Log.Runs(message.Id, Steady).Select(run => run.RetryCount).ShouldBe([0, 0]);
        Log.Runs(message.Id, Switched).Select(run => run.RetryCount).ShouldBe([0, 1, 0]);
    }

    [Fact]
    public async Task WithTheInboxAReplayRunsOnlyTheConsumerThatDidNotCompleteTheMessage()
    {
        // Arrange
        var message = new WithInbox(Guid.NewGuid());
        Log.Break(message.Id);
        await PublishAsync(message);
        await fixture.WaitForDeadLettersAsync($"{WithInboxQueue}.Error", 1, CancellationToken);
        Log.Repair(message.Id);

        // Act
        var replayed = await ReplayAsync(WithInboxQueue);
        await Log.WaitForRunsAsync(message.Id, Switched, 3, CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        Log.Runs(message.Id, Steady).Select(run => run.RetryCount).ShouldBe([0]);
        Log.Runs(message.Id, Switched).Select(run => run.RetryCount).ShouldBe([0, 1, 0]);
    }

    [Fact]
    public async Task ASharedDeadLetterQueueKeepsTheMessagesOfTheOtherQueueHoweverOftenItIsSearched()
    {
        // Arrange
        var shipment = new ShipmentSent(Guid.NewGuid());
        var invoice = new InvoiceCreated(Guid.NewGuid());
        Log.Break(shipment.Id);
        Log.Break(invoice.Id);
        await PublishAsync(shipment);
        await fixture.WaitForDeadLettersAsync(SharedDeadLetterQueue, 1, CancellationToken);
        await PublishAsync(invoice);
        await fixture.WaitForDeadLettersAsync(SharedDeadLetterQueue, 2, CancellationToken);
        Log.Repair(shipment.Id);
        Log.Repair(invoice.Id);

        // Act
        var replayedInvoices = await ReplayAsync(InvoicesQueue);
        for (var search = 0; search < 30; search++)
        {
            await fixture.WaitForDeadLettersAsync(SharedDeadLetterQueue, 1, CancellationToken);
            replayedInvoices += await ReplayAsync(InvoicesQueue);
        }

        await fixture.WaitForDeadLettersAsync(SharedDeadLetterQueue, 1, CancellationToken);
        var shipmentRunsBeforeItsReplay = Log.Runs(shipment.Id, Switched).Count;
        var replayedShipments = await ReplayAsync(ShipmentsQueue);
        await Log.WaitForRunsAsync(shipment.Id, Switched, 3, CancellationToken);
        await Log.WaitForRunsAsync(invoice.Id, Switched, 3, CancellationToken);

        // Assert
        replayedInvoices.ShouldBe(1);
        shipmentRunsBeforeItsReplay.ShouldBe(2);
        replayedShipments.ShouldBe(1);
        await fixture.WaitForDeadLettersAsync(SharedDeadLetterQueue, 0, CancellationToken);
    }

    [Fact]
    public async Task AMessageWhoseTypeNoConsumerKnowsComesBackAfterEachReplayUnchanged()
    {
        // Arrange
        const string UnknownType = "Acme.Unknown";
        var properties = new BasicProperties { Type = UnknownType, MessageId = "unknown-1" };
        await fixture.SendAsync(exchange: "", UnknownTypeQueue, properties, "{}"u8.ToArray(), CancellationToken);
        await fixture.WaitForDeadLettersAsync($"{UnknownTypeQueue}.Error", 1, CancellationToken);

        // Act
        var firstReplay = await ReplayAsync(UnknownTypeQueue);
        await fixture.WaitForDeadLettersAsync($"{UnknownTypeQueue}.Error", 1, CancellationToken);
        var secondReplay = await ReplayAsync(UnknownTypeQueue);
        await fixture.WaitForDeadLettersAsync($"{UnknownTypeQueue}.Error", 1, CancellationToken);

        // Assert
        firstReplay.ShouldBe(1);
        secondReplay.ShouldBe(1);
        var deadLetter = await fixture.TakeAsync($"{UnknownTypeQueue}.Error", CancellationToken);
        deadLetter.BasicProperties.Type.ShouldBe(UnknownType);
        deadLetter.BasicProperties.MessageId.ShouldBe("unknown-1");
        var death = deadLetter.BasicProperties.Headers.ShouldNotBeNull()["x-death"]
            .ShouldBeAssignableTo<IList>().ShouldNotBeNull()
            .Cast<IDictionary<string, object?>>().ShouldHaveSingleItem();
        Convert.ToInt64(death["count"], provider: null).ShouldBe(1);
    }

    [Fact]
    public async Task AMessageWithoutATypeIsResolvedByItsExchangeAndKeepsItsRoutingKeyThroughARetryAndAReplay()
    {
        // Arrange
        var message = new WithoutType(Guid.NewGuid());
        Log.Break(message.Id);
        var configuration = fixture.Services.GetRequiredService<IMessageConfigurationProvider>();
        var body = JsonSerializer.SerializeToUtf8Bytes(message, configuration.JsonSerializerOptions);
        await fixture.SendAsync(configuration.GetMessageConfiguration(typeof(WithoutType)).Exchange, "order.created", new BasicProperties(), body, CancellationToken);
        await fixture.WaitForDeadLettersAsync($"{WithoutTypeQueue}.Error", 1, CancellationToken);
        Log.Repair(message.Id);

        // Act
        var replayed = await ReplayAsync(WithoutTypeQueue);
        await Log.WaitForRunsAsync(message.Id, Switched, 3, CancellationToken);

        // Assert
        replayed.ShouldBe(1);
        var runs = Log.Runs(message.Id, Switched);
        runs.Select(run => run.RetryCount).ShouldBe([0, 1, 0]);
        runs.Select(run => run.RoutingKey).ShouldAllBe(routingKey => routingKey == "order.created");
    }

    private Task<int> ReplayAsync(string queueName) =>
        fixture.Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync(queueName, cancellationToken: CancellationToken);

    private async Task PublishAsync<TMessage>(TMessage message)
        where TMessage : notnull
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishAsync(message, CancellationToken);
    }

    /// <summary>
    /// Boots a minimal generic host with the real RabbitMQ transport against its own virtual host on the shared broker, and
    /// a relational inbox in its own database on the shared PostgreSQL server for the one message type that uses it.
    /// </summary>
    public sealed class BrokerHostFixture(IntegrationTestContainerHost containerHost) : IAsyncLifetime
    {
        private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";

        private readonly List<ITestContainer> _scopes = [];
        private IHost? _host;

        public IServiceProvider Services => _host?.Services
            ?? throw new InvalidOperationException("The fixture has not been initialized.");

        public ConsumerLog Log { get; } = new();

        public async ValueTask InitializeAsync()
        {
            var broker = await StartScopeAsync(containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single());
            var database = await StartScopeAsync(containerHost.Containers.OfType<PostgreSqlTestContainer>().Single());

            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration[$"ConnectionStrings:{broker.ConnectionStringKey}"] = broker.ConnectionString;
            builder.Services.AddSingleton(Log);
            builder.Services.AddDbContext<ReplayInboxDbContext>(options => options.UseNpgsql(database.ConnectionString));
            builder.Services.AddRelationalInbox<ReplayInboxDbContext>();
            builder.AddMessaging(messaging =>
            {
                ConfigureQueue(messaging, FailsAgainQueue, queue => queue.AddConsumer<SwitchedConsumer<FailsAgain>>());
                ConfigureQueue(messaging, WithoutInboxQueue, queue =>
                {
                    queue.AddConsumer<SteadyConsumer<WithoutInbox>>();
                    queue.AddConsumer<SwitchedConsumer<WithoutInbox>>();
                });
                ConfigureQueue(messaging, WithInboxQueue, queue =>
                {
                    queue.AddConsumer<SteadyConsumer<WithInbox>>();
                    queue.AddConsumer<SwitchedConsumer<WithInbox>>();
                });
                messaging.AddIdempotentInbox<WithInbox>();
                ConfigureQueue(messaging, InvoicesQueue, queue => queue.AddConsumer<SwitchedConsumer<InvoiceCreated>>(), SharedDeadLetterQueue);
                ConfigureQueue(messaging, ShipmentsQueue, queue => queue.AddConsumer<SwitchedConsumer<ShipmentSent>>(), SharedDeadLetterQueue);
                ConfigureQueue(messaging, UnknownTypeQueue, queue => queue.AddConsumer<SwitchedConsumer<KnownType>>());
                ConfigureQueue(messaging, WithoutTypeQueue, queue => queue.AddConsumer<SwitchedConsumer<WithoutType>>());
                messaging.UseRabbitMq(broker.ConnectionStringKey);
            });

            _host = builder.Build();
            await _host.Services.EnsureCreatedAsync<ReplayInboxDbContext>();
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

            foreach (var scope in _scopes)
            {
                await scope.DisposeAsync();
            }
        }

        /// <summary>
        /// Publishes a message as another client does, without the Vulthil publisher, and waits until a queue took it.
        /// </summary>
        public async Task SendAsync(string exchange, string routingKey, BasicProperties properties, byte[] body, CancellationToken cancellationToken)
        {
            var confirms = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
            await using var channel = await Services.GetRequiredService<IConnection>().CreateChannelAsync(confirms, cancellationToken);
            await channel.BasicPublishAsync(exchange, routingKey, mandatory: true, properties, body, cancellationToken);
        }

        /// <summary>
        /// Takes the next message out of <paramref name="queueName"/>.
        /// </summary>
        public async Task<BasicGetResult> TakeAsync(string queueName, CancellationToken cancellationToken)
        {
            await using var channel = await OpenChannelAsync(cancellationToken);
            return (await channel.BasicGetAsync(queueName, autoAck: true, cancellationToken)).ShouldNotBeNull();
        }

        /// <summary>
        /// Waits until <paramref name="deadLetterQueue"/> holds exactly <paramref name="count"/> messages.
        /// </summary>
        public async Task WaitForDeadLettersAsync(string deadLetterQueue, uint count, CancellationToken cancellationToken)
        {
            await using var channel = await OpenChannelAsync(cancellationToken);
            var last = 0u;
            var reached = await Polling.WaitAsync(
                TimeSpan.FromSeconds(30),
                async token =>
                {
                    last = await channel.MessageCountAsync(deadLetterQueue, token);
                    return last == count ? Result.Success() : Result.Failure(Polling.ConditionNotMet);
                },
                TimeSpan.FromMilliseconds(50),
                cancellationToken);

            reached.IsSuccess.ShouldBeTrue($"'{deadLetterQueue}' holds {last} messages instead of {count}.");
        }

        private Task<IChannel> OpenChannelAsync(CancellationToken cancellationToken) =>
            Services.GetRequiredService<IConnection>().CreateChannelAsync(cancellationToken: cancellationToken);

        private static void ConfigureQueue(IMessagingConfigurator messaging, string queueName, Action<IQueueConfigurator> addConsumers, string? deadLetterQueue = null) =>
            messaging.ConfigureQueue(queueName, queue =>
            {
                addConsumers(queue);
                queue.UseRetry(retry => retry.SetIntervals(TimeSpan.FromMilliseconds(100)));
                queue.UseDeadLetterQueue(deadLetterQueue);
            });

        private async Task<ITestContainerWithConnectionString> StartScopeAsync(ITestContainer container)
        {
            await containerHost.EnsureStartedAsync(container);
            var scope = ((ITestContainerScopeProvider)container).CreateScope($"deadletterreplay_{Guid.NewGuid().ToString("N")[..8]}");
            _scopes.Add(scope);
            await scope.InitializeAsync();
            return (ITestContainerWithConnectionString)scope;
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
    /// Records every run of every consumer and holds the messages that <see cref="SwitchedConsumer{TMessage}"/> must fail.
    /// </summary>
    public sealed class ConsumerLog
    {
        private readonly ConcurrentQueue<ConsumerRun> _runs = new();
        private readonly ConcurrentDictionary<Guid, byte> _broken = new();

        public void Break(Guid id) => _broken.TryAdd(id, 0);

        public void Repair(Guid id) => _broken.TryRemove(id, out _);

        public bool IsBroken(Guid id) => _broken.ContainsKey(id);

        public void Record(ConsumerRun run) => _runs.Enqueue(run);

        public IReadOnlyList<ConsumerRun> Runs(Guid id, string consumer) => [.. _runs.Where(run => run.Id == id && run.Consumer == consumer)];

        public async Task WaitForRunsAsync(Guid id, string consumer, int count, CancellationToken cancellationToken)
        {
            var reached = await Polling.WaitAsync(
                TimeSpan.FromSeconds(30),
                _ => Task.FromResult(Runs(id, consumer).Count >= count ? Result.Success() : Result.Failure(Polling.ConditionNotMet)),
                TimeSpan.FromMilliseconds(50),
                cancellationToken);

            reached.IsSuccess.ShouldBeTrue($"The {consumer} consumer ran {Runs(id, consumer).Count} times instead of {count}.");
        }
    }

    public sealed record ConsumerRun(Guid Id, string Consumer, int RetryCount, string? MessageId, string RoutingKey);

    public sealed class SteadyConsumer<TMessage>(ConsumerLog log) : IConsumer<TMessage>
        where TMessage : class, IReplayMessage
    {
        public Task ConsumeAsync(IMessageContext<TMessage> messageContext, CancellationToken cancellationToken = default)
        {
            log.Record(new ConsumerRun(messageContext.Message.Id, Steady, messageContext.RetryCount, messageContext.MessageId, messageContext.RoutingKey));
            return Task.CompletedTask;
        }
    }

    public sealed class SwitchedConsumer<TMessage>(ConsumerLog log) : IConsumer<TMessage>
        where TMessage : class, IReplayMessage
    {
        public Task ConsumeAsync(IMessageContext<TMessage> messageContext, CancellationToken cancellationToken = default)
        {
            log.Record(new ConsumerRun(messageContext.Message.Id, Switched, messageContext.RetryCount, messageContext.MessageId, messageContext.RoutingKey));
            return log.IsBroken(messageContext.Message.Id)
                ? throw new InvalidOperationException("The test switched this message to fail.")
                : Task.CompletedTask;
        }
    }

    public sealed class ReplayInboxDbContext(DbContextOptions<ReplayInboxDbContext> options) : DbContext(options), ISaveInboxMessages
    {
        public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyRelationalInbox();
    }

    public interface IReplayMessage
    {
        Guid Id { get; }
    }

    public sealed record FailsAgain(Guid Id) : IReplayMessage;

    public sealed record WithoutInbox(Guid Id) : IReplayMessage;

    public sealed record WithInbox(Guid Id) : IReplayMessage;

    public sealed record InvoiceCreated(Guid Id) : IReplayMessage;

    public sealed record ShipmentSent(Guid Id) : IReplayMessage;

    public sealed record KnownType(Guid Id) : IReplayMessage;

    public sealed record WithoutType(Guid Id) : IReplayMessage;
}
