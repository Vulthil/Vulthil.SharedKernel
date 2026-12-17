namespace Vulthil.Varig.Messaging;

/// <summary>Sets where the messages that workflows send go on the Vulthil.Messaging bus.</summary>
public sealed class VulthilMessagingBuilder
{
    private readonly MessagingTransportOptions _options;

    internal VulthilMessagingBuilder(MessagingTransportOptions options) => _options = options;

    /// <summary>
    /// Sends every <typeparamref name="TMessage"/> to one endpoint, such as <c>queue:shipping</c>, instead of publishing it.
    /// </summary>
    /// <typeparam name="TMessage">The message type. Varig needs it registered with <c>AddMessage</c> too.</typeparam>
    /// <param name="address">The endpoint address, in the form <c>ISendEndpointProvider</c> takes.</param>
    /// <returns>The builder, to chain registrations.</returns>
    /// <remarks>
    /// A publish reaches every queue that subscribes, and none when no queue subscribes. A send goes to one queue, and
    /// fails when that queue does not exist on a broker transport, so the message stays in Varig's outbox and is sent
    /// again. A second call for the same type replaces the address.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    public VulthilMessagingBuilder SendTo<TMessage>(Uri address)
        where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(address);
        _options.Destinations[typeof(TMessage)] = address;
        return this;
    }
}
