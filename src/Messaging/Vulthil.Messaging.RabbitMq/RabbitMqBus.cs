using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.RabbitMq;

internal sealed class RabbitMqBus : ITransport, IAsyncDisposable
{
    private readonly DeliveryDispatcher _dispatcher;
    private readonly IConnection _connection;
    private readonly IMessageConfigurationProvider _messageConfigurationProvider;
    private readonly RabbitMqBusStartupStatus _startupStatus;
    private readonly ILogger<RabbitMqBus> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly List<RabbitMqConsumerWorker> _workers = [];

    public RabbitMqBus(
        DeliveryDispatcher dispatcher,
        IConnection connection,
        IMessageConfigurationProvider messageConfigurationProvider,
        RabbitMqBusStartupStatus startupStatus,
        ILogger<RabbitMqBus> logger,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider)
    {
        _dispatcher = dispatcher;
        _connection = connection;
        _messageConfigurationProvider = messageConfigurationProvider;
        _startupStatus = startupStatus;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider;
    }

    /// <remarks>
    /// A failed start disposes any partially-created consumer workers, closes a consumer channel that no worker owns
    /// yet, and rethrows without faulting the readiness signal, so the hosting consumer service can retry a transient
    /// failure (such as a broker that is still coming up) while <see cref="RabbitMqBusStartupStatus.Ready"/> stays
    /// pending until a start attempt succeeds. Fresh per-queue dispatch plans are built for every attempt (rather than
    /// kept as instance state) so a retry after a partial failure starts each queue from an empty registry instead of
    /// the handlers (or request-consumer bookkeeping) left over from the attempt that failed.
    /// </remarks>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var queues = _messageConfigurationProvider.QueueDefinitions;
            MessagingLog.BusStarting(_logger, queues.Count);

            var queuePlans = queues
                .Select(queue => (queue, new QueueDispatchPlans(_messageConfigurationProvider, queue)))
                .ToList();
            await SetupTopology(queuePlans, cancellationToken).ConfigureAwait(false);
            await StartConsumersAsync(queuePlans, cancellationToken).ConfigureAwait(false);

            MessagingLog.BusStarted(_logger);
            _startupStatus.MarkStarted();
        }
        catch (Exception)
        {
            await StopWorkersAsync(ExpiredStopDeadline).ConfigureAwait(false);
            throw;
        }
    }

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
        _startupStatus.Ready.WaitAsync(cancellationToken);

    /// <remarks>
    /// Stops every consumer at the same time: each one starts no new delivery, waits for the deliveries being handled
    /// until <paramref name="cancellationToken"/> fires, and closes its channel (see
    /// <see cref="RabbitMqConsumerWorker.StopAsync"/>). The connection and the declared topology stay, so
    /// <see cref="StartAsync"/> consumes again with new consumers.
    /// </remarks>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await StopWorkersAsync(cancellationToken).ConfigureAwait(false);
        MessagingLog.BusStopped(_logger);
    }

    /// <remarks>
    /// A partitioned queue dispatches in FIFO order from a single channel so the worker can assign deliveries to
    /// partition lanes in arrival order; parallelism comes from the lanes (bounded by <c>PrefetchCount</c>) rather
    /// than concurrent dispatch.
    /// </remarks>
    private async Task StartConsumersAsync(List<(QueueDefinition Queue, QueueDispatchPlans Plans)> queuePlans, CancellationToken cancellationToken)
    {
        var workerLogger = _loggerFactory.CreateLogger<RabbitMqConsumerWorker>();

        foreach (var (queue, plans) in queuePlans)
        {
            var channelCount = plans.IsPartitioned ? 1 : queue.ChannelCount;
            var dispatchConcurrency = plans.IsPartitioned ? (ushort)1 : queue.ConcurrencyLimit;

            for (int i = 0; i < channelCount; i++)
            {
                var options = new CreateChannelOptions(
                    publisherConfirmationsEnabled: false,
                    publisherConfirmationTrackingEnabled: false,
                    consumerDispatchConcurrency: dispatchConcurrency
                );

                var channel = await _connection.CreateChannelAsync(options, cancellationToken).ConfigureAwait(false);
                RabbitMqConsumerWorker worker;
                try
                {
                    await channel.BasicQosAsync(0, queue.PrefetchCount, false, cancellationToken).ConfigureAwait(false);

                    worker = new RabbitMqConsumerWorker(
                        _dispatcher,
                        queue,
                        channel,
                        plans,
                        _messageConfigurationProvider,
                        workerLogger,
                        _timeProvider,
                        i);
                }
                catch
                {
                    // The failed start disposes only the tracked workers, and a retry opens new channels, so a channel
                    // that no worker owns yet would stay open on the connection.
                    await channel.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                _workers.Add(worker);
            }
        }
        await Task.WhenAll(_workers.Select(worker => worker.StartAsync(cancellationToken))).ConfigureAwait(false);
    }

    /// <remarks>
    /// The fault exchange is a shared topic exchange: every terminal consume failure publishes a <c>Fault&lt;T&gt;</c>
    /// here by convention with the faulted message's URN as the routing key, so a subscriber binds its queue with
    /// <c>"#"</c> to observe all faults or with a specific URN to filter by faulted message type.
    /// </remarks>
    private async Task SetupTopology(List<(QueueDefinition Queue, QueueDispatchPlans Plans)> queuePlans, CancellationToken cancellationToken)
    {
        using var channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        await channel.ExchangeDeclareAsync(
            exchange: _messageConfigurationProvider.FaultExchangeName,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var (queue, plans) in queuePlans)
        {
            await SetupQueueTopology(queue, plans, channel, cancellationToken).ConfigureAwait(false);
            MessagingLog.QueueDeclared(_logger, queue.Name, queue.Registrations.Count);
        }
    }

    /// <remarks>
    /// The retry exchange and queue carry delayed re-deliveries only. A partitioned queue and an in-memory policy
    /// retry in-process, and request consumers never retry, so none of them needs the retry topology.
    /// </remarks>
    private static bool NeedsRetryTopology(QueueDefinition queue, QueueDispatchPlans plans) =>
        !plans.IsPartitioned && queue.Registrations
            .Where(static registration => registration is not RequestConsumerRegistration)
            .Any(registration => (registration.RetryPolicy ?? queue.DefaultRetryPolicy) is { InMemory: false });

    /// <remarks>
    /// A partitioned queue's per-key order only holds within one process; a single active consumer keeps one instance
    /// active (others stand by for failover) so ordering survives across load-balanced consumers. Partitioned queues
    /// opt in automatically; any queue can request it explicitly.
    /// </remarks>
    private async Task SetupQueueTopology(QueueDefinition queue, QueueDispatchPlans plans, IChannel channel, CancellationToken cancellationToken)
    {
        WarnUnresolvableIgnoredExceptions(queue);

        await channel.ExchangeDeclareAsync(
            exchange: queue.Name,
            type: queue.ExchangeType.ToRabbitExchangeType(),
            durable: queue.ExchangeDurable,
            autoDelete: queue.ExchangeAutoDelete,
            arguments: queue.ExchangeArguments,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var args = new Dictionary<string, object?>();
        if (queue.IsQuorum)
        {
            args.Add("x-queue-type", "quorum");
        }

        if (plans.UsesSingleActiveConsumer)
        {
            args.Add("x-single-active-consumer", true);
        }

        if (queue.DeadLetter is { Enabled: true })
        {
            var dlx = queue.DeadLetter.ExchangeName ?? $"{queue.Name}.Error";
            var dlq = queue.DeadLetter.QueueName ?? $"{queue.Name}.Error";

            await channel.ExchangeDeclareAsync(dlx, ExchangeType.Fanout, true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueDeclareAsync(dlq, true, false, false, arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(dlq, dlx, "#", cancellationToken: cancellationToken).ConfigureAwait(false);

            args.Add("x-dead-letter-exchange", dlx);
        }

        if (NeedsRetryTopology(queue, plans))
        {
            var retryExchange = $"{queue.Name}.Retry";
            var retryQueue = $"{queue.Name}.Retry";

            var retryArgs = new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = queue.Name,
                ["x-queue-type"] = "quorum",
            };

            await channel.ExchangeDeclareAsync(retryExchange, ExchangeType.Topic, true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueDeclareAsync(retryQueue, true, false, false, retryArgs, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(retryQueue, retryExchange, "#", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await channel.QueueDeclareAsync(
            queue: queue.Name,
            durable: queue.IsQuorum || queue.Durable,
            exclusive: !queue.IsQuorum && queue.Exclusive,
            autoDelete: queue.AutoDelete,
            arguments: args,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await channel.QueueBindAsync(
            queue: queue.Name,
            exchange: queue.Name,
            routingKey: string.Empty,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var subscription in queue.Subscriptions)
        {
            var messageConfig = _messageConfigurationProvider.GetMessageConfiguration(subscription.MessageType.Type);
            var exchangeName = messageConfig.Exchange;

            await channel.ExchangeDeclareAsync(
                exchange: exchangeName,
                type: messageConfig.ExchangeType.ToRabbitExchangeType(),
                durable: messageConfig.Durable,
                autoDelete: messageConfig.AutoDelete,
                arguments: messageConfig.Arguments,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await channel.ExchangeBindAsync(
                destination: queue.Name,
                source: exchangeName,
                routingKey: subscription.RoutingKey ?? string.Empty,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Logs a startup warning for every configured ignored-exception name that does not resolve to a CLR
    /// type: <c>Type.GetType</c> returns <see langword="null"/> for names outside the core library unless
    /// they are assembly-qualified, and a silently unresolved name means the exception the user meant to
    /// exclude is retried anyway.
    /// </summary>
    private void WarnUnresolvableIgnoredExceptions(QueueDefinition queue)
    {
        var policies = new HashSet<RetryPolicyDefinition>(ReferenceEqualityComparer.Instance);
        if (queue.DefaultRetryPolicy is { } defaultPolicy)
        {
            policies.Add(defaultPolicy);
        }

        foreach (var registration in queue.Registrations)
        {
            if (registration.RetryPolicy is { } policy)
            {
                policies.Add(policy);
            }
        }

        var unresolvableNames = policies
            .SelectMany(static policy => policy.IgnoreExceptions)
            .Where(static name => Type.GetType(name, false) is null);
        foreach (var name in unresolvableNames)
        {
            MessagingLog.IgnoredExceptionUnresolvable(_logger, queue.Name, name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopWorkersAsync(ExpiredStopDeadline).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Gets the stop deadline of a disposal or a failed start: nobody waits for the deliveries being handled, so their
    /// handlers are canceled at once and the channels close after them in the background.
    /// </summary>
    private static CancellationToken ExpiredStopDeadline => new(canceled: true);

    /// <summary>
    /// Stops every consumer worker at the same time, even when one of them fails, and empties the list, so a later
    /// start never keeps a worker of an earlier start. Every worker is marked as stopping before any of them stops
    /// (see <see cref="RabbitMqConsumerWorker.BeginStop"/>).
    /// </summary>
    /// <exception cref="AggregateException">One or more workers failed to stop; every other worker was still stopped.</exception>
    private async Task StopWorkersAsync(CancellationToken stopDeadline)
    {
        var workers = _workers.ToArray();
        _workers.Clear();

        foreach (var worker in workers)
        {
            worker.BeginStop();
        }

        var stops = workers.Select(worker => worker.StopAsync(stopDeadline)).ToArray();
        await Task.WhenAll(stops).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        var failures = stops
            .Where(static stop => stop.IsFaulted)
            .SelectMany(static stop => stop.Exception!.InnerExceptions)
            .ToList();
        if (failures.Count > 0)
        {
            throw new AggregateException("Stopping one or more RabbitMQ consumers failed.", failures);
        }
    }
}
