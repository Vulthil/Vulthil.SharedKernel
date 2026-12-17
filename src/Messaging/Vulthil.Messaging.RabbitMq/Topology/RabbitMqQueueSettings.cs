namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// The settings that the bus declares a queue with.
/// </summary>
internal sealed record RabbitMqQueueSettings(bool Durable, bool Exclusive, bool AutoDelete, Dictionary<string, object?> Arguments);
