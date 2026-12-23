using Vulthil.Results;

namespace Orders.Domain.Orders;

/// <summary>
/// The errors of a description change. It is a union, because other operations share <see cref="OrderNotFound"/> and a
/// record can have only one base record.
/// </summary>
public union ChangeDescriptionError(OrderNotFound, DescriptionUnchanged);

[ErrorType(ErrorType.Conflict)]
public sealed record DescriptionUnchanged() : Error("Order.DescriptionUnchanged", "The order already has that description.");
