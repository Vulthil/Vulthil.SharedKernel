using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq.Publishing;

internal interface IInternalPublisher
{
    /// <summary>
    /// Publishes a built message over its message type's fanout/topic exchange, declaring the exchange first.
    /// </summary>
    Task InternalPublishAsync(
        RabbitMqOutgoingMessage message,
        MessageConfiguration messageConfiguration,
        CancellationToken cancellationToken);

    /// <summary>
    /// Publishes a built message that must reach a queue: a send, or the copy of a delivery for its queue's retry queue.
    /// It completes when the broker confirmed the message, and throws when the broker refused it or no queue took it. No
    /// topology declaration is performed — the consuming side owns the destination queue.
    /// </summary>
    Task InternalSendAsync(
        RabbitMqOutgoingMessage message,
        CancellationToken cancellationToken);
}
