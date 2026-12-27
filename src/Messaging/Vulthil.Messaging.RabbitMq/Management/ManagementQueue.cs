namespace Vulthil.Messaging.RabbitMq.Management;

/// <summary>
/// What the RabbitMQ management API lists about a queue that the bus needs.
/// </summary>
/// <param name="Messages">
/// The count of all messages in the queue: the ready ones, the ones that consumers took and did not settle yet, and the
/// ones that wait for their delivery time. It is <see langword="null"/> when the API lists no count for the queue.
/// </param>
/// <param name="MessagesDelayed">
/// The count of messages that wait for their delivery time, or <see langword="null"/> when the API lists no such count,
/// as on a broker that cannot hold messages.
/// </param>
/// <param name="SingleActiveConsumer">
/// A value indicating whether the queue exists with the <c>x-single-active-consumer</c> argument, so the broker sends its
/// deliveries to one consumer at a time.
/// </param>
internal sealed record ManagementQueue(long? Messages, long? MessagesDelayed, bool SingleActiveConsumer);
