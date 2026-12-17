namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// What the topology check does for each queue, and how often.
/// </summary>
internal sealed record TopologyCheckSettings(TimeSpan Interval, bool RemoveStaleBindings, bool RecreateChangedQueues);
