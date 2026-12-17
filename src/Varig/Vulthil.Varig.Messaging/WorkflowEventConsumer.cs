using Varig;
using Vulthil.Messaging.Abstractions.Consumers;

namespace Vulthil.Varig.Messaging;

internal sealed class WorkflowEventConsumer<TEvent>(IWorkflowClient client) : IConsumer<TEvent>
    where TEvent : class
{
    public Task ConsumeAsync(IMessageContext<TEvent> messageContext, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageContext);
        return client.ReceiveEventAsync(messageContext.Message, messageContext.MessageId, cancellationToken);
    }
}
