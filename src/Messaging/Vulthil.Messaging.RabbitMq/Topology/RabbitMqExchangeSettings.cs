namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// The settings that the bus declares a queue's own exchange with.
/// </summary>
internal sealed record RabbitMqExchangeSettings(string Type, bool Durable, bool AutoDelete, Dictionary<string, object?> Arguments);
