using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Varig.Storage;
using Vulthil.SharedKernel.Outbox;
using OutboxMessage = Vulthil.SharedKernel.Outbox.OutboxMessage;

namespace Vulthil.Varig;

internal sealed class OutboxWorkflowStarter(
    IOutboxStore outboxStore,
    IWorkflowRunFactory runFactory,
    IOptions<OutboxProcessingOptions> outboxProcessingOptions,
    TimeProvider timeProvider) : IWorkflowStarter
{
    public void Start<TWorkflow>(string workflowId, object input)
        where TWorkflow : class
    {
        var run = runFactory.CreateRun<TWorkflow>(workflowId, input);
        var activity = outboxProcessingOptions.Value.EnableTracing ? Activity.Current : null;
        var request = new WorkflowStartRequested(run);
        outboxStore.AddOutboxMessage(new OutboxMessage
        {
            Type = OutboxMessageTypes.NameOf(typeof(WorkflowStartRequested)),
            // The outbox reads a domain event back with the default settings, so it is written with them.
            Content = JsonSerializer.Serialize(request),
            OccurredOnUtc = timeProvider.GetUtcNow(),
            Destination = OutboxDestination.DomainEvent,
            TraceParent = activity?.Id,
            TraceState = activity?.TraceStateString,
        });
    }
}
