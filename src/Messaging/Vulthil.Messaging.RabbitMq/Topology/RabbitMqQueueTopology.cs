using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RabbitMQ.Client;
using Vulthil.Messaging.Queues;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// The bindings that the bus declares into one queue: its own exchange to the queue, and every subscribed message
/// exchange to the queue's own exchange. The declaration at start and the stale binding check both use this one set,
/// so the check never removes a binding that the declaration adds.
/// </summary>
internal sealed class RabbitMqQueueTopology
{
    private const int FingerprintBytes = 8;

    private readonly IReadOnlyList<(MessageConfiguration Source, RabbitMqBinding Binding)> _subscriptionBindings;

    private RabbitMqQueueTopology(string queueName, IReadOnlyList<(MessageConfiguration Source, RabbitMqBinding Binding)> subscriptionBindings)
    {
        QueueName = queueName;
        _subscriptionBindings = subscriptionBindings;
        Bindings =
        [
            new RabbitMqBinding(queueName, RabbitMqBindingDestination.Queue, queueName, string.Empty),
            .. subscriptionBindings.Select(static subscription => subscription.Binding),
        ];
        Fingerprint = ComputeFingerprint(Bindings);
    }

    public string QueueName { get; }

    public IReadOnlyList<RabbitMqBinding> Bindings { get; }

    /// <summary>
    /// Gets a short hash of <see cref="Bindings"/> that does not depend on their order. Every process that declares the
    /// same bindings for the queue gets the same value, so it can go into the consumer tag (see
    /// <see cref="RabbitMqConsumerTag"/>).
    /// </summary>
    public string Fingerprint { get; }

    public static RabbitMqQueueTopology Create(QueueDefinition queue, IMessageConfigurationProvider messageConfigurationProvider)
    {
        var subscriptionBindings = queue.Subscriptions
            .Select(subscription =>
            {
                var source = messageConfigurationProvider.GetMessageConfiguration(subscription.MessageType.Type);
                var binding = new RabbitMqBinding(source.Exchange, RabbitMqBindingDestination.Exchange, queue.Name, subscription.RoutingKey ?? string.Empty);
                return (source, binding);
            })
            .ToList();

        return new RabbitMqQueueTopology(queue.Name, subscriptionBindings);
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

        foreach (var (source, binding) in _subscriptionBindings)
        {
            await channel.ExchangeDeclareAsync(
                exchange: source.Exchange,
                type: source.ExchangeType.ToRabbitExchangeType(),
                durable: source.Durable,
                autoDelete: source.AutoDelete,
                arguments: source.Arguments,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await channel.ExchangeBindAsync(
                destination: binding.Destination,
                source: binding.Source,
                routingKey: binding.RoutingKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <remarks>
    /// Each field is prefixed with its length, so names that contain the separators cannot make two different binding
    /// sets hash to the same text.
    /// </remarks>
    private static string ComputeFingerprint(IEnumerable<RabbitMqBinding> bindings)
    {
        var canonical = string.Concat(bindings
            .Select(static binding => string.Create(
                CultureInfo.InvariantCulture,
                $"{binding.Source.Length}:{binding.Source}|{binding.DestinationKind}|{binding.Destination.Length}:{binding.Destination}|{binding.RoutingKey.Length}:{binding.RoutingKey};"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash, 0, FingerprintBytes);
    }
}
