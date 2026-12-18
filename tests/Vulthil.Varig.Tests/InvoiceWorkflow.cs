using Varig;

namespace Vulthil.Varig.Tests;

public sealed class InvoiceWorkflow : Workflow<OrderInput, string>
{
    public override Task<string> RunAsync(OrderInput input, IWorkflowContext context) =>
        Task.FromResult($"invoiced {input.OrderId}");
}
