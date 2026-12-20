using Varig;
using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig;

internal sealed class WorkflowStartRequestedHandler(IWorkflowClient client) : IDomainEventHandler<WorkflowStartRequested>
{
    public Task HandleAsync(WorkflowStartRequested notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return client.StartRunAsync(notification.Run, cancellationToken);
    }
}
