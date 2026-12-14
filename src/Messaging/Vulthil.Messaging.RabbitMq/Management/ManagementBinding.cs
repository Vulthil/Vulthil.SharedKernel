using System.Text.Json;
using System.Text.Json.Serialization;
using Vulthil.Messaging.RabbitMq.Topology;

namespace Vulthil.Messaging.RabbitMq.Management;

/// <summary>
/// A binding as the RabbitMQ management HTTP API lists it. <see cref="PropertiesKey"/> is the API's key for the
/// routing key and the arguments, which addresses the binding when the bus deletes it.
/// </summary>
internal sealed record ManagementBinding(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("destination")] string Destination,
    [property: JsonPropertyName("destination_type")] string DestinationType,
    [property: JsonPropertyName("routing_key")] string RoutingKey,
    [property: JsonPropertyName("arguments")] IReadOnlyDictionary<string, JsonElement>? Arguments,
    [property: JsonPropertyName("properties_key")] string PropertiesKey)
{
    public RabbitMqBindingDestination? DestinationKind => DestinationType switch
    {
        "queue" => RabbitMqBindingDestination.Queue,
        "exchange" => RabbitMqBindingDestination.Exchange,
        _ => null,
    };

    /// <summary>
    /// Gets a value indicating whether the binding comes from the default exchange, which binds every queue to its own
    /// name; RabbitMQ does not let a client remove that binding.
    /// </summary>
    public bool IsFromDefaultExchange => Source.Length == 0;

    public bool HasArguments => Arguments is { Count: > 0 };

    public RabbitMqBinding? ToRabbitMqBinding() =>
        DestinationKind is { } destinationKind ? new RabbitMqBinding(Source, destinationKind, Destination, RoutingKey) : null;
}
