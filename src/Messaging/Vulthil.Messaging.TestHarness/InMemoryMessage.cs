using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

// A broker keeps the routing key and the reply queue next to the envelope, not in it, and a retry or a replay needs both
// again. The routing key of a send is the name of its queue. A one-way message has no reply queue.
internal sealed record InMemoryMessage(MessageEnvelope Envelope, string RoutingKey, string? ReplyTo = null);
