using System.Text.Json.Serialization;

namespace Orders.Application.Checkout;

/// <summary>
/// The result of a checkout saga. The store keeps it as JSON, and the converter writes the name of the member, so a new
/// member in any position keeps the stored results readable.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CheckoutOutcome>))]
public enum CheckoutOutcome
{
    Shipped,
    Canceled,
    Expired,
}
