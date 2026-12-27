using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RabbitMQ.Client;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.Consumers;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// What the bus declares for one queue: the queue's own exchange, its dead-letter and retry topology, the queue, and
/// the bindings into it (its own exchange to the queue, and every subscribed message exchange to the queue's own
/// exchange). The declaration at start, the stale binding check and the re-create of a changed queue all use this one
/// description, so none of them can drift from the others.
/// </summary>
internal sealed class RabbitMqQueueTopology
{
    public const string SingleActiveConsumerArgument = "x-single-active-consumer";

    private const int FingerprintBytes = 8;

    private readonly IReadOnlyList<(MessageConfiguration Source, RabbitMqBinding Binding)> _subscriptionBindings;
    private readonly RabbitMqExchangeSettings _exchange;
    private readonly RabbitMqQueueSettings _queue;
    private readonly (string Exchange, string Queue)? _deadLetter;

    private RabbitMqQueueTopology(
        string queueName,
        RabbitMqExchangeSettings exchange,
        RabbitMqQueueSettings queue,
        (string Exchange, string Queue)? deadLetter,
        bool hasRetryTopology,
        IReadOnlyList<(MessageConfiguration Source, RabbitMqBinding Binding)> subscriptionBindings)
    {
        QueueName = queueName;
        _exchange = exchange;
        _queue = queue;
        _deadLetter = deadLetter;
        RetryQueueName = hasRetryTopology ? $"{queueName}.Retry" : null;
        _subscriptionBindings = subscriptionBindings;
        Bindings =
        [
            new RabbitMqBinding(queueName, RabbitMqBindingDestination.Queue, queueName, string.Empty),
            .. subscriptionBindings.Select(static subscription => subscription.Binding),
        ];
        Fingerprint = ComputeFingerprint(Bindings, exchange, queue);
    }

    public string QueueName { get; }

    /// <summary>
    /// Gets the name of the queue that holds the queue's messages while the bus re-creates the queue or its exchange.
    /// </summary>
    public string HoldingQueueName => $"{QueueName}.Recreate";

    /// <summary>
    /// Gets the name of the exclusive queue that only one connection can hold, so only one process re-creates the
    /// queue at a time.
    /// </summary>
    public string LockQueueName => $"{QueueName}.Recreate.Lock";

    /// <summary>
    /// Gets the name of the queue whose arguments hold the back-off after a drain that did not end in time (see
    /// <see cref="DrainBackoff"/>).
    /// </summary>
    public string DrainBackoffQueueName => $"{QueueName}.Recreate.Backoff";

    /// <summary>
    /// Gets the name of the queue's retry queue, or <see langword="null"/> when the queue has no retry topology.
    /// </summary>
    public string? RetryQueueName { get; }

    /// <summary>
    /// Gets a value indicating whether the queue is exclusive to the connection that declares it. No other process
    /// consumes such a queue, so the bus never re-creates it.
    /// </summary>
    public bool IsExclusive => _queue.Exclusive;

    /// <summary>
    /// Gets a value indicating whether the queue is declared with a single active consumer, so that the broker sends
    /// its deliveries to one consumer at a time and the order holds across instances.
    /// </summary>
    public bool UsesSingleActiveConsumer => _queue.Arguments.ContainsKey(SingleActiveConsumerArgument);

    public IReadOnlyList<RabbitMqBinding> Bindings { get; }

    /// <summary>
    /// Gets a short hash of the queue's settings, its own exchange's settings and <see cref="Bindings"/> that does not
    /// depend on the order of the bindings. Every process that declares the same topology for the queue gets the same
    /// value, so it can go into the consumer tag (see <see cref="RabbitMqConsumerTag"/>).
    /// </summary>
    public string Fingerprint { get; }

    /// <summary>
    /// Gets which of the declared settings the broker refused because the queue or its exchange exists with other
    /// settings.
    /// </summary>
    public RabbitMqSettingsDrift Drift { get; } = new();

    public static RabbitMqQueueTopology Create(QueueDefinition queue, IMessageConfigurationProvider messageConfigurationProvider, QueueDispatchPlans plans)
    {
        var subscriptionBindings = queue.Subscriptions
            .Select(subscription =>
            {
                var source = messageConfigurationProvider.GetMessageConfiguration(subscription.MessageType.Type);
                var binding = new RabbitMqBinding(source.Exchange, RabbitMqBindingDestination.Exchange, queue.Name, subscription.RoutingKey ?? string.Empty);
                return (source, binding);
            })
            .ToList();

        var deadLetter = ResolveDeadLetter(queue);
        var exchange = new RabbitMqExchangeSettings(
            queue.ExchangeType.ToRabbitExchangeType(),
            queue.ExchangeDurable,
            queue.ExchangeAutoDelete,
            new Dictionary<string, object?>(queue.ExchangeArguments));

        return new RabbitMqQueueTopology(
            queue.Name,
            exchange,
            CreateQueueSettings(queue, plans, deadLetter?.Exchange),
            deadLetter,
            NeedsRetryTopology(queue, plans),
            subscriptionBindings);
    }

    /// <summary>
    /// Gets the names of the queue's dead-letter exchange and queue, or <see langword="null"/> when it has none.
    /// </summary>
    public static (string Exchange, string Queue)? ResolveDeadLetter(QueueDefinition queue) =>
        queue.DeadLetter is { Enabled: true } definition
            ? (definition.ExchangeName ?? $"{queue.Name}.Error", definition.QueueName ?? $"{queue.Name}.Error")
            : null;

    /// <summary>
    /// Declares the queue's own exchange. The broker refuses the declare with <c>406 PRECONDITION_FAILED</c> when the
    /// exchange exists with another type or other arguments.
    /// </summary>
    public Task DeclareExchangeAsync(IChannel channel, CancellationToken cancellationToken) =>
        channel.ExchangeDeclareAsync(
            exchange: QueueName,
            type: _exchange.Type,
            durable: _exchange.Durable,
            autoDelete: _exchange.AutoDelete,
            arguments: _exchange.Arguments,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Declares the queue. The broker refuses the declare with <c>406 PRECONDITION_FAILED</c> when the queue exists
    /// with other settings.
    /// </summary>
    public Task DeclareQueueAsync(IChannel channel, CancellationToken cancellationToken) =>
        channel.QueueDeclareAsync(
            queue: QueueName,
            durable: _queue.Durable,
            exclusive: _queue.Exclusive,
            autoDelete: _queue.AutoDelete,
            arguments: _queue.Arguments,
            cancellationToken: cancellationToken);

    /// <remarks>
    /// The retry exchange and queue carry delayed re-deliveries only: the retry queue dead-letters each expired message
    /// into the queue's own exchange.
    /// </remarks>
    public async Task DeclareDeadLetterAndRetryAsync(IChannel channel, CancellationToken cancellationToken)
    {
        if (_deadLetter is (var deadLetterExchange, var deadLetterQueue))
        {
            await channel.ExchangeDeclareAsync(deadLetterExchange, ExchangeType.Fanout, true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueDeclareAsync(deadLetterQueue, true, false, false, arguments: QuorumArguments(), cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(deadLetterQueue, deadLetterExchange, "#", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (RetryQueueName is { } retryName)
        {
            var retryArguments = QuorumArguments();
            retryArguments["x-dead-letter-exchange"] = QueueName;

            await channel.ExchangeDeclareAsync(retryName, ExchangeType.Topic, true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueDeclareAsync(retryName, true, false, false, retryArguments, cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(retryName, retryName, "#", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <remarks>
    /// Every declaration is idempotent, so the stale binding check runs this again to restore a binding that another
    /// process removed while it ran a different topology. A subscribed message exchange is declared before its binding,
    /// because the binding fails when its source does not exist.
    /// </remarks>
    public async Task DeclareBindingsAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.QueueBindAsync(
            queue: QueueName,
            exchange: QueueName,
            routingKey: string.Empty,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await DeclareSubscriptionBindingsAsync(channel, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Declares every subscribed message exchange and binds it to the queue's own exchange.
    /// </summary>
    public async Task DeclareSubscriptionBindingsAsync(IChannel channel, CancellationToken cancellationToken)
    {
        foreach (var (source, binding) in _subscriptionBindings)
        {
            await DeclareSourceExchangeAsync(channel, source, cancellationToken).ConfigureAwait(false);

            await channel.ExchangeBindAsync(
                destination: binding.Destination,
                source: binding.Source,
                routingKey: binding.RoutingKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Binds every subscribed message exchange straight to <paramref name="queue"/>, with the routing key of its
    /// subscription, so the messages still reach that queue while the queue's own exchange does not exist.
    /// </summary>
    public async Task BindSubscriptionsToQueueAsync(IChannel channel, string queue, CancellationToken cancellationToken)
    {
        foreach (var (source, binding) in _subscriptionBindings)
        {
            await DeclareSourceExchangeAsync(channel, source, cancellationToken).ConfigureAwait(false);
            await channel.QueueBindAsync(queue, binding.Source, binding.RoutingKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes the bindings that <see cref="BindSubscriptionsToQueueAsync"/> adds. The broker accepts the removal of a
    /// binding that does not exist, so this also cleans up after a run that stopped part of the way.
    /// </summary>
    public async Task UnbindSubscriptionsFromQueueAsync(IChannel channel, string queue, CancellationToken cancellationToken)
    {
        foreach (var (_, binding) in _subscriptionBindings)
        {
            await channel.QueueUnbindAsync(queue, binding.Source, binding.RoutingKey, arguments: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task DeclareSourceExchangeAsync(IChannel channel, MessageConfiguration source, CancellationToken cancellationToken) =>
        channel.ExchangeDeclareAsync(
            exchange: source.Exchange,
            type: source.ExchangeType.ToRabbitExchangeType(),
            durable: source.Durable,
            autoDelete: source.AutoDelete,
            arguments: source.Arguments,
            cancellationToken: cancellationToken);

    /// <remarks>
    /// A partitioned queue's per-key order only holds within one process; a single active consumer keeps one instance
    /// active (others stand by for failover) so ordering survives across load-balanced consumers. Partitioned queues
    /// opt in automatically; any queue can request it explicitly. A quorum queue is always durable and never exclusive.
    /// </remarks>
    private static RabbitMqQueueSettings CreateQueueSettings(QueueDefinition queue, QueueDispatchPlans plans, string? deadLetterExchange)
    {
        var arguments = new Dictionary<string, object?>();
        if (queue.IsQuorum)
        {
            arguments.Add("x-queue-type", "quorum");
        }

        if (plans.UsesSingleActiveConsumer)
        {
            arguments.Add(SingleActiveConsumerArgument, true);
        }

        if (deadLetterExchange is not null)
        {
            arguments.Add("x-dead-letter-exchange", deadLetterExchange);
        }

        return new RabbitMqQueueSettings(
            Durable: queue.IsQuorum || queue.Durable,
            Exclusive: !queue.IsQuorum && queue.Exclusive,
            AutoDelete: queue.AutoDelete,
            arguments);
    }

    /// <remarks>
    /// A partitioned queue and an in-memory policy retry in-process, and request consumers never retry, so none of them
    /// needs the retry topology.
    /// </remarks>
    private static bool NeedsRetryTopology(QueueDefinition queue, QueueDispatchPlans plans) =>
        !plans.IsPartitioned && queue.Registrations
            .Where(static registration => registration is not RequestConsumerRegistration)
            .Any(registration => (registration.RetryPolicy ?? queue.DefaultRetryPolicy) is { InMemory: false });

    private static Dictionary<string, object?> QuorumArguments() => new() { ["x-queue-type"] = "quorum" };

    /// <remarks>
    /// Each field is prefixed with its length, so names that contain the separators cannot make two different
    /// topologies hash to the same text. An argument value carries its type name, so <c>true</c> and <c>"true"</c>
    /// differ, as they do for the broker.
    /// </remarks>
    private static string ComputeFingerprint(IEnumerable<RabbitMqBinding> bindings, RabbitMqExchangeSettings exchange, RabbitMqQueueSettings queue)
    {
        var canonicalBindings = string.Concat(bindings
            .Select(static binding => Invariant(
                $"binding|{Field(binding.Source)}|{binding.DestinationKind}|{Field(binding.Destination)}|{Field(binding.RoutingKey)};"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));

        var canonicalExchange = Invariant(
            $"exchange|{Field(exchange.Type)}|{exchange.Durable}|{exchange.AutoDelete}|{CanonicalArguments(exchange.Arguments)};");
        var canonicalQueue = Invariant(
            $"queue|{queue.Durable}|{queue.Exclusive}|{queue.AutoDelete}|{CanonicalArguments(queue.Arguments)};");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalExchange + canonicalQueue + canonicalBindings));
        return Convert.ToHexStringLower(hash, 0, FingerprintBytes);
    }

    private static string CanonicalArguments(IReadOnlyDictionary<string, object?> arguments) =>
        string.Concat(arguments
            .Select(static argument => Invariant(
                $"{Field(argument.Key)}={Field(argument.Value?.GetType().Name ?? "null")}:{Field(Convert.ToString(argument.Value, CultureInfo.InvariantCulture) ?? string.Empty)},"))
            .Order(StringComparer.Ordinal));

    private static string Field(string value) => Invariant($"{value.Length}:{value}");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
