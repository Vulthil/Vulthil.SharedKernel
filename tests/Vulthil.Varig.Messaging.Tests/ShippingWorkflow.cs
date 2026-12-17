using Varig;

namespace Vulthil.Varig.Messaging.Tests;

public sealed class ShippingWorkflow : Workflow<OrderInput, string>
{
    public override async Task<string> RunAsync(OrderInput input, IWorkflowContext context)
    {
        await context.SendAsync("ship", new ShipOrder(input.OrderId));
        return "shipped";
    }
}
