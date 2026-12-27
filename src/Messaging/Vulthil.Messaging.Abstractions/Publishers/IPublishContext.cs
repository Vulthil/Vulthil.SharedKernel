namespace Vulthil.Messaging.Abstractions.Publishers;

/// <summary>
/// Provides a write-only context for configuring outgoing message properties. Every member sets a value on the
/// message being published; nothing is read back through this interface.
/// </summary>
public interface IPublishContext
{
    /// <summary>
    /// Sets the routing key for the published message.
    /// </summary>
    /// <param name="routingKey">The routing key.</param>
    void SetRoutingKey(string routingKey);
    /// <summary>
    /// Sets the correlation identifier for the published message.
    /// </summary>
    /// <param name="correlationId">The correlation identifier.</param>
    void SetCorrelationId(string correlationId);
    /// <summary>
    /// Sets the unique message identifier assigned to the outgoing message.
    /// </summary>
    /// <param name="messageId">The message identifier.</param>
    void SetMessageId(string messageId);
    /// <summary>
    /// Sets the conversation identifier that groups related messages across services.
    /// </summary>
    /// <param name="conversationId">The conversation identifier.</param>
    void SetConversationId(string conversationId);
    /// <summary>
    /// Sets the identifier of the message that initiated this chain.
    /// </summary>
    /// <param name="initiatorId">The initiator identifier.</param>
    void SetInitiatorId(string initiatorId);
    /// <summary>
    /// Sets the address where replies to this message should be sent.
    /// </summary>
    /// <param name="responseAddress">The response address.</param>
    void SetResponseAddress(Uri responseAddress);
    /// <summary>
    /// Sets the address where fault notifications for this message should be sent.
    /// </summary>
    /// <param name="faultAddress">The fault address.</param>
    void SetFaultAddress(Uri faultAddress);
    /// <summary>
    /// Sets the time at which the broker delivers the message. The broker takes the message at once and holds it until
    /// then, so no consumer gets it earlier; a time that is not in the future delivers it at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The time is absolute, so it does not move when the message leaves later than the call, for example through the
    /// transactional outbox. It counts in whole milliseconds, and a finer value rounds up. A message that waits cannot be
    /// canceled, and it arrives after a message without a delivery time that is published later.
    /// </para>
    /// <para>
    /// RabbitMQ holds a message only from version 4.4, and only in a quorum queue. The RabbitMQ transport refuses to
    /// publish the message to an older version or to another broker, but it cannot see the type of the target queue: a
    /// classic queue delivers the message at once.
    /// </para>
    /// </remarks>
    /// <param name="deliveryTime">The time at which the broker delivers the message.</param>
    /// <exception cref="NotSupportedException">
    /// The context does not support a delivery time: the context of a request never does, and neither does an
    /// implementation of this interface that does not define this member.
    /// </exception>
    void SetDeliveryTime(DateTimeOffset deliveryTime)
        => throw new NotSupportedException($"The publish context '{GetType().FullName}' does not support a delivery time, so the message cannot be delayed.");
    /// <summary>
    /// Adds a custom header to the published message.
    /// </summary>
    /// <param name="key">The header key.</param>
    /// <param name="value">The header value.</param>
    void AddHeader(string key, object? value);
    /// <summary>
    /// Adds multiple custom headers to the published message. Any header collection fits, including the read-only
    /// <see cref="Consumers.IMessageContext.Headers"/> of a consumed message.
    /// </summary>
    /// <param name="headers">The headers to add.</param>
    void AddHeaders(IEnumerable<KeyValuePair<string, object?>> headers);
}
