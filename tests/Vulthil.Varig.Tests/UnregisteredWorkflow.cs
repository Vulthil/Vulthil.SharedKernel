using Varig;

namespace Vulthil.Varig.Tests;

public sealed class UnregisteredWorkflow : Workflow<OrderInput, string>
{
    public override Task<string> RunAsync(OrderInput input, IWorkflowContext context) => Task.FromResult(input.OrderId);
}
