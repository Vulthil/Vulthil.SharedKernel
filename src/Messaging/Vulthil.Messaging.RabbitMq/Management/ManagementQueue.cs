namespace Vulthil.Messaging.RabbitMq.Management;

/// <summary>
/// What the RabbitMQ management API lists about a queue that the bus needs.
/// </summary>
/// <param name="MessagesUnacknowledged">
/// The count of messages that consumers took and did not settle yet, or <see langword="null"/> when the API lists no
/// count for the queue.
/// </param>
internal sealed record ManagementQueue(long? MessagesUnacknowledged);
