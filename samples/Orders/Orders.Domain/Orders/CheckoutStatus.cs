using System.Text.Json.Serialization;

namespace Orders.Domain.Orders;

/// <summary>
/// Where the checkout of an order is. An order has at most one checkout, so a checkout that ended never opens again.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CheckoutStatus>))]
public enum CheckoutStatus
{
    None,
    Open,
    Completed,
    Canceled,
}
