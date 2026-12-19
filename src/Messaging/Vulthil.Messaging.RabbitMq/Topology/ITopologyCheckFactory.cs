using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq.Topology;

internal interface ITopologyCheckFactory
{
    /// <summary>
    /// Gets a value indicating whether the bus re-creates a queue or a queue exchange that exists with other settings.
    /// The declare then consumes such a queue as it is until the topology check re-creates it.
    /// </summary>
    bool RecreatesChangedQueues { get; }

    /// <summary>
    /// Starts a topology check for the queues of one bus start, or returns <see langword="null"/> when both stale
    /// binding removal and the re-create of changed queues are off.
    /// </summary>
    TopologyCheck? Start(IConnection connection, IReadOnlyList<ConsumedQueue> queues);

    /// <summary>
    /// Reads through the management API whether the queue exists with a single active consumer.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the management API is unknown, the queue does not exist, or the read fails.
    /// </returns>
    Task<bool?> HasSingleActiveConsumerAsync(string queue, CancellationToken cancellationToken);
}
