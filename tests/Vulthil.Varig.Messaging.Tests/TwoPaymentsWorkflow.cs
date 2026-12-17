using Varig;

namespace Vulthil.Varig.Messaging.Tests;

public sealed class TwoPaymentsWorkflow : Workflow<OrderInput, string>
{
    public override async Task<string> RunAsync(OrderInput input, IWorkflowContext context)
    {
        var first = await context.WaitForEventAsync<PaymentReceived>("first-payment", input.OrderId, TimeSpan.FromDays(1));
        var second = await context.WaitForEventAsync<PaymentReceived>("second-payment", input.OrderId, TimeSpan.FromDays(1));
        return $"paid {first?.Amount} and {second?.Amount}";
    }
}
