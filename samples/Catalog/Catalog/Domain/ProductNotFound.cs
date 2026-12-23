using Vulthil.Results;

namespace Catalog.Domain;

[ErrorType(ErrorType.NotFound)]
public sealed record ProductNotFound(Guid ProductId) : Error("Product.NotFound", $"Product {ProductId} was not found.");
