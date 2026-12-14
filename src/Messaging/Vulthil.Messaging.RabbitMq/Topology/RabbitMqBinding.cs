namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// A binding without arguments. Value equality is ordinal, as RabbitMQ compares names and routing keys.
/// </summary>
internal sealed record RabbitMqBinding(string Source, RabbitMqBindingDestination DestinationKind, string Destination, string RoutingKey);
