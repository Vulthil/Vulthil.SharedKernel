using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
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
/// Runs the documented delayed-retry policy (exponential intervals with jitter) against a real RabbitMQ broker. The
/// broker accepts only a whole number of milliseconds as a per-message TTL and closes the channel on anything else,
/// so this pins the path end to end: the first attempt fails, the worker republishes to the retry queue with the
/// jittered delay as the TTL, and the message returns through the dead-letter route and succeeds. Other tests break the
/// retry route on the broker: the worker then keeps a failed message that the broker does not store for a retry. A last
/// test publishes as another broker user, whose user id the broker does not accept from the bus.
/// </summary>
public sealed class RabbitMqDelayedRetryIntegrationTests(RabbitMqDelayedRetryIntegrationTests.BrokerHostFixture fixture)
    : BaseUnitTestCase, IClassFixture<RabbitMqDelayedRetryIntegrationTests.BrokerHostFixture>
{
    private const string DeadLetteredQueue = "broken-retry-dead-lettered";
    private const string InProcessQueue = "broken-retry-in-process";
    private const string OtherUserQueue = "other-user-retry";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AFailedDeliveryComesBackThroughTheRetryQueueUnderTheDocumentedJitteredPolicy()
    {
        // Arrange
        var probe = new RetryProbe(Guid.NewGuid());
        await using var scope = fixture.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        // Act
        await publisher.PublishAsync(probe, CancellationToken);
        var attempts = await fixture.Attempts.WaitForSuccessAsync(probe.Id, TimeSpan.FromSeconds(30), CancellationToken);

        // Assert
        attempts.ShouldBe(2);
    }

    [Theory]
    [InlineData(BrokenRetryRoute.QueueDeleted)]
    [InlineData(BrokenRetryRoute.QueueFull)]
    [InlineData(BrokenRetryRoute.ExchangeDeleted)]
    public async Task EveryFailedMessageThatTheBrokerDoesNotStoreForARetryGoesToTheDeadLetterQueue(BrokenRetryRoute route)
    {
        // Arrange
        await using var connection = await fixture.ConnectAsync(CancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        await BreakTheRetryRouteAsync(channel, DeadLetteredQueue, route);
        await using var scope = fixture.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
        var first = new DeadLetteredProbe(Guid.NewGuid());
        var second = new DeadLetteredProbe(Guid.NewGuid());

        // Act
        await publisher.PublishAsync(first, CancellationToken);
        var firstDeadLetter = await WaitForADeadLetterAsync(channel, $"{DeadLetteredQueue}.Error");
        await publisher.PublishAsync(second, CancellationToken);
        var secondDeadLetter = await WaitForADeadLetterAsync(channel, $"{DeadLetteredQueue}.Error");

        // Assert
        firstDeadLetter.ShouldContain(first.Id.ToString());
        secondDeadLetter.ShouldContain(second.Id.ToString());
        fixture.Attempts.CountOf(first.Id).ShouldBe(1);
        fixture.Attempts.CountOf(second.Id).ShouldBe(1);
    }

    [Fact]
    public async Task WithoutADeadLetterQueueAFailedMessageThatTheBrokerDoesNotStoreForARetryIsRetriedInTheProcess()
    {
        // Arrange
        await using var connection = await fixture.ConnectAsync(CancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        await BreakTheRetryRouteAsync(channel, InProcessQueue, BrokenRetryRoute.QueueDeleted);
        await using var scope = fixture.Services.CreateAsyncScope();
        var probe = new InProcessProbe(Guid.NewGuid());

        // Act
        await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishAsync(probe, CancellationToken);
        var attempts = await fixture.Attempts.WaitForSuccessAsync(probe.Id, Patience, CancellationToken);

        // Assert
        attempts.ShouldBe(2);
    }

    [Fact]
    public async Task AFailedMessageWithTheUserIdOfAnotherBrokerUserComesBackThroughTheRetryQueue()
    {
        // Arrange
        var user = await fixture.CreateBrokerUserAsync();
        await using var connection = await fixture.ConnectAsync(CancellationToken, user);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: CancellationToken);
        var probe = new OtherUserProbe(Guid.NewGuid());
        var properties = new BasicProperties { Type = typeof(OtherUserProbe).FullName, UserId = user };

        // Act
        await channel.BasicPublishAsync(OtherUserQueue, string.Empty, mandatory: true, properties, JsonSerializer.SerializeToUtf8Bytes(probe), CancellationToken);
        var attempts = await fixture.Attempts.WaitForSuccessAsync(probe.Id, Patience, CancellationToken);

        // Assert
        attempts.ShouldBe(2);
    }

    /// <remarks>
    /// The broker accepts a delete of a queue that does not exist, so each route can be broken after any other one.
    /// </remarks>
    private static async Task BreakTheRetryRouteAsync(IChannel channel, string queueName, BrokenRetryRoute route)
    {
        var retryName = $"{queueName}.Retry";
        await channel.QueueDeleteAsync(retryName, cancellationToken: CancellationToken);
        if (route == BrokenRetryRoute.ExchangeDeleted)
        {
            await channel.ExchangeDeleteAsync(retryName, cancellationToken: CancellationToken);
            return;
        }

        await channel.ExchangeDeclareAsync(retryName, ExchangeType.Topic, durable: true, cancellationToken: CancellationToken);
        if (route == BrokenRetryRoute.QueueFull)
        {
            var arguments = new Dictionary<string, object?> { ["x-max-length"] = 0, ["x-overflow"] = "reject-publish" };
            await channel.QueueDeclareAsync(retryName, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: CancellationToken);
            await channel.QueueBindAsync(retryName, retryName, "#", cancellationToken: CancellationToken);
        }
    }

    private static async Task<string> WaitForADeadLetterAsync(IChannel channel, string deadLetterQueue)
    {
        var deadLetter = await Polling.WaitAsync(
            Patience,
            async cancellationToken => await channel.BasicGetAsync(deadLetterQueue, autoAck: true, cancellationToken) is { } message
                ? Result.Success(Encoding.UTF8.GetString(message.Body.Span))
                : Result.Failure<string>(Error.Failure("RabbitMq.DeadLetter.Missing", "The dead-letter queue is empty.")),
            TimeSpan.FromMilliseconds(100),
            CancellationToken);

        deadLetter.IsSuccess.ShouldBeTrue($"No message arrived in '{deadLetterQueue}'.");
        return deadLetter.Value;
    }

    /// <summary>
    /// Boots a minimal generic host with the real RabbitMQ transport against its own virtual host on the shared
    /// broker: one queue whose consumer fails the first attempt at each message, retried through the delayed retry
    /// queue with the policy the messaging docs show, two queues whose retry route the tests break, one with a
    /// dead-letter queue and one without, and a queue for messages of another broker user.
    /// </summary>
    public sealed class BrokerHostFixture(IntegrationTestContainerHost containerHost) : IAsyncLifetime
    {
        private const string BusHealthCheckName = "vulthil_messaging_rabbitmq_bus";
        private const string BrokerUserPassword = "other-user-password";

        private readonly string _virtualHost = $"delayedretry_{Guid.NewGuid().ToString("N")[..8]}";
        private readonly List<string> _brokerUsers = [];
        private ITestContainer? _brokerScope;
        private IHost? _host;
        private string? _connectionString;

        public IServiceProvider Services => _host?.Services
            ?? throw new InvalidOperationException("The fixture has not been initialized.");

        public AttemptLog Attempts { get; } = new();

        private IMessageBrokerTestContainer Container => containerHost.Containers.OfType<IMessageBrokerTestContainer>().Single();

        public async ValueTask InitializeAsync()
        {
            await containerHost.EnsureStartedAsync(Container);

            _brokerScope = Container.CreateScope(_virtualHost);
            await _brokerScope.InitializeAsync();
            var connectionSource = (ITestContainerWithConnectionString)_brokerScope;
            _connectionString = connectionSource.ConnectionString;

            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Configuration[$"ConnectionStrings:{connectionSource.ConnectionStringKey}"] = connectionSource.ConnectionString;
            builder.Services.AddSingleton(Attempts);
            builder.AddMessaging(messaging =>
            {
                messaging.ConfigureQueue("delayed-retry", queue =>
                {
                    queue.Subscribe<RetryProbe>();
                    queue.AddConsumer<FailFirstAttemptConsumer>();
                    queue.UseRetry(retry =>
                    {
                        retry.Exponential(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
                        retry.UseJitter(0.2);
                    });
                });
                messaging.ConfigureQueue(DeadLetteredQueue, queue =>
                {
                    queue.AddConsumer<AlwaysFailingConsumer>();
                    queue.UseRetry(retry => retry.SetIntervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
                    queue.UseDeadLetterQueue();
                });
                messaging.ConfigureQueue(InProcessQueue, queue =>
                {
                    queue.AddConsumer<FailFirstInProcessAttemptConsumer>();
                    queue.UseRetry(retry => retry.SetIntervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
                });
                messaging.ConfigureQueue(OtherUserQueue, queue =>
                {
                    queue.AddConsumer<FailFirstOtherUserAttemptConsumer>();
                    queue.UseRetry(retry => retry.SetIntervals(TimeSpan.FromSeconds(1)));
                    queue.UseDeadLetterQueue();
                });
                messaging.UseRabbitMq(connectionSource.ConnectionStringKey);
            });

            _host = builder.Build();
            await _host.StartAsync();
            await WaitForTheBusAsync(_host.Services.GetRequiredService<HealthCheckService>());
        }

        /// <summary>
        /// Opens a connection of its own to the fixture's virtual host, so a test can change the topology behind the bus or
        /// publish as another broker user (see <see cref="CreateBrokerUserAsync"/>).
        /// </summary>
        public Task<IConnection> ConnectAsync(CancellationToken cancellationToken, string? user = null)
        {
            var factory = new ConnectionFactory { Uri = new Uri(_connectionString!) };
            if (user is not null)
            {
                factory.UserName = user;
                factory.Password = BrokerUserPassword;
            }

            return factory.CreateConnectionAsync(cancellationToken);
        }

        /// <summary>
        /// Creates a broker user with full rights on the fixture's virtual host, and returns its name.
        /// </summary>
        public async Task<string> CreateBrokerUserAsync()
        {
            var user = $"publisher_{Guid.NewGuid().ToString("N")[..8]}";
            await Container.RunBrokerCommandAsync("add_user", user, BrokerUserPassword);
            _brokerUsers.Add(user);
            await Container.RunBrokerCommandAsync("set_permissions", "-p", _virtualHost, user, ".*", ".*", ".*");
            return user;
        }

        public async ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);

            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }

            foreach (var user in _brokerUsers)
            {
                await Container.RunBrokerCommandAsync("delete_user", user);
            }

            await (_brokerScope?.DisposeAsync() ?? ValueTask.CompletedTask);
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
    /// Counts the attempts at each message and completes a waiter when that message's consumer succeeds.
    /// </summary>
    public sealed class AttemptLog
    {
        private readonly ConcurrentDictionary<Guid, int> _attempts = new();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<int>> _successes = new();

        public int RecordAttempt(Guid messageId) => _attempts.AddOrUpdate(messageId, 1, static (_, attempts) => attempts + 1);

        public int CountOf(Guid messageId) => _attempts.GetValueOrDefault(messageId);

        public Task FailTheFirstAttemptAsync(Guid messageId)
        {
            var attempt = RecordAttempt(messageId);
            if (attempt == 1)
            {
                throw new InvalidOperationException("The first attempt at each message fails.");
            }

            Success(messageId).TrySetResult(attempt);
            return Task.CompletedTask;
        }

        public Task<int> WaitForSuccessAsync(Guid messageId, TimeSpan timeout, CancellationToken cancellationToken) =>
            Success(messageId).Task.WaitAsync(timeout, cancellationToken);

        private TaskCompletionSource<int> Success(Guid messageId) =>
            _successes.GetOrAdd(messageId, static _ => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public sealed class FailFirstAttemptConsumer(AttemptLog attempts) : IConsumer<RetryProbe>
    {
        public Task ConsumeAsync(IMessageContext<RetryProbe> messageContext, CancellationToken cancellationToken = default)
            => attempts.FailTheFirstAttemptAsync(messageContext.Message.Id);
    }

    public sealed class FailFirstInProcessAttemptConsumer(AttemptLog attempts) : IConsumer<InProcessProbe>
    {
        public Task ConsumeAsync(IMessageContext<InProcessProbe> messageContext, CancellationToken cancellationToken = default)
            => attempts.FailTheFirstAttemptAsync(messageContext.Message.Id);
    }

    public sealed class FailFirstOtherUserAttemptConsumer(AttemptLog attempts) : IConsumer<OtherUserProbe>
    {
        public Task ConsumeAsync(IMessageContext<OtherUserProbe> messageContext, CancellationToken cancellationToken = default)
            => attempts.FailTheFirstAttemptAsync(messageContext.Message.Id);
    }

    public sealed class AlwaysFailingConsumer(AttemptLog attempts) : IConsumer<DeadLetteredProbe>
    {
        public Task ConsumeAsync(IMessageContext<DeadLetteredProbe> messageContext, CancellationToken cancellationToken = default)
        {
            attempts.RecordAttempt(messageContext.Message.Id);
            throw new InvalidOperationException("Every attempt at each message fails.");
        }
    }

    public enum BrokenRetryRoute
    {
        QueueDeleted,
        QueueFull,
        ExchangeDeleted,
    }

    public sealed record RetryProbe(Guid Id);

    public sealed record InProcessProbe(Guid Id);

    public sealed record DeadLetteredProbe(Guid Id);

    public sealed record OtherUserProbe(Guid Id);
}
