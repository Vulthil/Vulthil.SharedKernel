using Varig;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

internal sealed class DomainEventWorkflowStart<TDomainEvent, TWorkflow>(
    IWorkflowClient client,
    Func<TDomainEvent, string> workflowId,
    Func<TDomainEvent, object> input) : IDomainEventHandler<TDomainEvent>
    where TDomainEvent : IDomainEvent
    where TWorkflow : Workflow
{
    public Task HandleAsync(TDomainEvent notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return client.StartAsync<TWorkflow>(workflowId(notification), input(notification), cancellationToken);
    }
}
