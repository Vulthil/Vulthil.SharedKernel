using Orders.Application.Payments;
using Orders.Application.Shipping;
using Orders.Domain.Orders.Events;
using Varig;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Checkout;

/// <summary>
/// Ships an order when the customer checked it out and paid for it. The checkout is a domain event of this service and
/// the payment comes from the broker, so either one can arrive first. When the customer cancels, or does not pay in time,
/// the saga ends the checkout and gives the money back.
/// </summary>
/// <remarks>
/// The saga is a Varig workflow: Varig saves the result of each wait, step and send in the service's own database, and
/// after a crash the method runs again from the top with the saved results. Each step runs a command of this service, so
/// the changes of a step commit together.
/// </remarks>
public sealed class CheckoutSaga(
    ICommandHandler<CompleteCheckoutCommand, Result> completeCheckout,
    ICommandHandler<CancelCheckoutCommand, Result> cancelCheckout,
    IPaymentProvider paymentProvider) : Workflow<Guid, CheckoutOutcome>
{
    public static readonly TimeSpan PaymentPeriod = TimeSpan.FromDays(3);

    public static readonly TimeSpan LatePaymentPeriod = TimeSpan.FromHours(1);

    private static readonly RetryPolicy Retry = RetryPolicy.Exponential(maxAttempts: 10);

    public override async Task<CheckoutOutcome> RunAsync(Guid orderId, IWorkflowContext context)
    {
        var compensation = new Compensation(context);
        OrderCheckedOutDomainEvent? checkout = null;
        PaymentReceived? payment = null;
        var number = 0;

        while (checkout is null || payment is null)
        {
            number++;
            var received = await context.WaitForAnyEventAsync(
                $"event-{number}",
                ExpectedEvents(orderId, checkout, payment),
                timeout: PaymentPeriod);
            switch (received)
            {
                case OrderCheckedOutDomainEvent checkedOut:
                    checkout = checkedOut;
                    break;
                case PaymentReceived paid:
                    payment = paid;
                    AddRefund(compensation, paid);
                    break;
                default:
                    await EndWithoutShipmentAsync(orderId, payment, compensation, context);
                    return received is null ? CheckoutOutcome.Expired : CheckoutOutcome.Canceled;
            }
        }

        await context.StepAsync(
            "complete-checkout",
            step => RunAsync(completeCheckout, new CompleteCheckoutCommand(orderId), step),
            Retry);
        await context.SendAsync("create-shipment", new CreateShipment(orderId, checkout.Recipient));
        return CheckoutOutcome.Shipped;
    }

    private static List<ExpectedEvent> ExpectedEvents(Guid orderId, OrderCheckedOutDomainEvent? checkout, PaymentReceived? payment)
    {
        var correlationKey = orderId.ToString();
        List<ExpectedEvent> expected = [ExpectedEvent.Of<CheckoutCancellationRequestedDomainEvent>(correlationKey)];
        if (checkout is null)
        {
            expected.Add(ExpectedEvent.Of<OrderCheckedOutDomainEvent>(correlationKey));
        }

        if (payment is null)
        {
            expected.Add(ExpectedEvent.Of<PaymentReceived>(correlationKey));
        }

        return expected;
    }

    private async Task EndWithoutShipmentAsync(
        Guid orderId,
        PaymentReceived? payment,
        Compensation compensation,
        IWorkflowContext context)
    {
        await context.StepAsync(
            "cancel-checkout",
            step => RunAsync(cancelCheckout, new CancelCheckoutCommand(orderId), step),
            Retry);

        // The customer can pay at the moment the checkout ends, and an event for a finished run reaches nobody. So the
        // saga stays open for a late payment, to give that money back too.
        if (payment is null)
        {
            var latePayment = await context.WaitForEventAsync<PaymentReceived>(
                "late-payment", correlationKey: orderId.ToString(), timeout: LatePaymentPeriod);
            if (latePayment is not null)
            {
                AddRefund(compensation, latePayment);
            }
        }

        await compensation.CompensateAsync();
    }

    private void AddRefund(Compensation compensation, PaymentReceived payment) =>
        compensation.Add(
            "refund",
            step => paymentProvider.RefundAsync(payment.PaymentId, step.IdempotencyKey, step.CancellationToken),
            Retry);

    private static async Task RunAsync<TCommand>(ICommandHandler<TCommand, Result> handler, TCommand command, StepContext step)
        where TCommand : ICommand<Result>
    {
        var result = await handler.HandleAsync(command, step.CancellationToken);
        if (result.IsFailure)
        {
            // Varig tries a step again, and in the end undoes the saga, only when the step throws.
            throw new InvalidOperationException($"The step '{step.StepName}' failed: {result.Error.Description}");
        }
    }
}
