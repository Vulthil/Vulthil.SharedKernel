using Varig.Messaging;
using Vulthil.Messaging.Transport;

namespace Vulthil.Varig.Messaging;

// Sends through the transport, below the publish filters, so the transactional outbox of Vulthil.Messaging never
// captures a message that Varig's own outbox already stores.
internal sealed class VulthilMessagingTransport(
    ITransportPublisher publisher,
    ITransportSendEndpointProvider sendEndpointProvider,
    MessagingTransportOptions options) : IMessageTransport
{
    internal const string WorkflowIdHeader = "varig-workflow-id";

    public async Task SendAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var context = new PublishContext();
        context.SetMessageId(message.MessageId);
        context.AddHeader(WorkflowIdHeader, message.WorkflowId);
        if (options.Destinations.TryGetValue(message.MessageType, out var address))
        {
            var endpoint = await sendEndpointProvider.GetSendEndpointAsync(address, cancellationToken).ConfigureAwait(false);
            await endpoint.SendAsync(message.Message, context, cancellationToken).ConfigureAwait(false);
            return;
        }

        await publisher.PublishAsync(message.Message, context, cancellationToken).ConfigureAwait(false);
    }
}
