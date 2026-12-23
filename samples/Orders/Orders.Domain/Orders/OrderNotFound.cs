using Vulthil.Results;

namespace Orders.Domain.Orders;

[ErrorType(ErrorType.NotFound)]
public sealed record OrderNotFound(Guid OrderId) : Error("Order.NotFound", $"Order {OrderId} was not found.");
