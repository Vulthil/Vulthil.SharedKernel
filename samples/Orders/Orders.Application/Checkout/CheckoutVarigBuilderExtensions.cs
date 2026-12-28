using Orders.Application.Payments;
using Orders.Application.Shipping;
using Orders.Domain.Orders.Events;
using Varig;

namespace Orders.Application.Checkout;

public static class CheckoutVarigBuilderExtensions
{
    /// <summary>
    /// Registers the saga, the message it sends and the events it takes. The service and the tests share it, so the
    /// tests run the saga with the registration of the service.
    /// </summary>
    /// <remarks>
    /// Each event can be the first one, so each event starts the saga. An event that comes first and starts no run is
    /// lost for the saga.
    /// </remarks>
    public static VarigBuilder AddCheckoutSaga(this VarigBuilder varig) => varig
        .AddWorkflow<CheckoutSaga>()
        .AddMessage<CreateShipment>()
        .AddEvent<OrderCheckedOutDomainEvent>(checkout => checkout.OrderId.Value.ToString())
        .AddEvent<PaymentReceived>(payment => payment.OrderId.ToString())
        .AddEvent<CheckoutCancellationRequestedDomainEvent>(cancellation => cancellation.OrderId.Value.ToString())
        .StartOnEvent<OrderCheckedOutDomainEvent, CheckoutSaga>(checkout => checkout.OrderId.Value.ToString(), checkout => checkout.OrderId.Value)
        .StartOnEvent<PaymentReceived, CheckoutSaga>(payment => payment.OrderId.ToString(), payment => payment.OrderId)
        .StartOnEvent<CheckoutCancellationRequestedDomainEvent, CheckoutSaga>(cancellation => cancellation.OrderId.Value.ToString(), cancellation => cancellation.OrderId.Value);
}
