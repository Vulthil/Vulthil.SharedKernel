using Varig;

namespace Vulthil.Varig.Messaging.Tests;

public sealed class PaymentWorkflow : Workflow<OrderInput, string>
{
    public override async Task<string> RunAsync(OrderInput input, IWorkflowContext context)
    {
        var payment = await context.WaitForEventAsync<PaymentReceived>("payment", input.OrderId, TimeSpan.FromDays(1));
        return payment is null ? "unpaid" : $"paid {payment.Amount}";
    }
}
