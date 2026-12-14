namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// A queue that the bus consumes, with the tags of this process's own consumers on it.
/// </summary>
internal sealed record ConsumedQueue(RabbitMqQueueTopology Topology, IReadOnlySet<string> OwnConsumerTags);
