using Orders.Application.Fulfillments;
using Orders.Domain.Orders;

namespace Orders.Application.Orders;

public sealed record OrderDto(
    Guid Id,
    string Description,
    DateTimeOffset? ShippedAtUtc,
    CheckoutStatus Checkout,
    IReadOnlyList<FulfillmentDto> Fulfillments)
{
    internal static OrderDto FromModel(Order order, IReadOnlyList<FulfillmentDto> fulfillments) =>
        new(order.Id.Value, order.Description, order.ShippedAtUtc, order.Checkout, fulfillments);
}
