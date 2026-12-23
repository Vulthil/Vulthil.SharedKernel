using Vulthil.Results;

namespace Orders.Domain.Fulfillments;

[ErrorType(ErrorType.NotFound)]
public sealed record FulfillmentNotFound(Guid FulfillmentId)
    : Error("Fulfillment.NotFound", $"Fulfillment {FulfillmentId} was not found.");
