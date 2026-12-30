using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// Helpers for the in-memory receive path: deserializes an envelope payload and builds a live
/// <see cref="MessageContext{TMessage}"/> bound to the harness's in-memory publisher and send-endpoint
/// provider, so a consumer's nested publishes and sends flow back through the harness.
/// </summary>
internal static class InMemoryContext
{
    public static object Deserialize(InMemoryMessage message, Type messageType, IMessageConfigurationProvider provider)
        => message.Envelope.Message.Deserialize(messageType, provider.JsonSerializerOptions)
            ?? throw new InvalidOperationException($"The in-memory transport could not deserialize a '{message.Envelope.MessageType}' payload.");

    public static MessageContext<TMessage> Create<TMessage>(
        IServiceProvider scope,
        TMessage body,
        InMemoryMessage message,
        CancellationToken cancellationToken,
        int retryCount = 0)
        where TMessage : notnull
        => Create(
            body,
            message,
            retryCount,
            scope.GetRequiredService<IPublisher>(),
            scope.GetRequiredService<ISendEndpointProvider>(),
            cancellationToken);

    // For code that only reads the message, such as a partition key selector. A broker transport gives it no publisher too.
    public static MessageContext<TMessage> CreateReadOnly<TMessage>(TMessage body, InMemoryMessage message)
        where TMessage : notnull
        => Create(body, message, retryCount: 0, publisher: null, sendEndpointProvider: null, CancellationToken.None);

    private static MessageContext<TMessage> Create<TMessage>(
        TMessage body,
        InMemoryMessage message,
        int retryCount,
        IPublisher? publisher,
        ISendEndpointProvider? sendEndpointProvider,
        CancellationToken cancellationToken)
        where TMessage : notnull
        => MessageContext.CreateFromEnvelope(
            body,
            message.Envelope,
            message.RoutingKey,
            redelivered: false,
            retryCount,
            message.ReplyTo,
            publisher,
            sendEndpointProvider,
            cancellationToken);
}
