using Varig.Storage;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

internal sealed class WorkflowStartRequestedHandler(IWorkflowStore store) : IDomainEventHandler<WorkflowStartRequested>
{
    public Task HandleAsync(WorkflowStartRequested notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return store.CreateRunAsync(notification.Run, cancellationToken);
    }
}
