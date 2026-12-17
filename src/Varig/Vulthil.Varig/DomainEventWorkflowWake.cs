using Varig;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

internal sealed class DomainEventWorkflowWake<TDomainEvent>(IWorkflowClient client, Func<TDomainEvent, string> eventId)
    : IDomainEventHandler<TDomainEvent>
    where TDomainEvent : class, IDomainEvent
{
    public Task HandleAsync(TDomainEvent notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return client.ReceiveEventAsync(notification, eventId(notification), cancellationToken);
    }
}
