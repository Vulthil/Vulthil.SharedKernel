using Vulthil.Results;

namespace Catalog.Domain;

/// <summary>
/// The errors of adding a product. The record is closed, so the compiler knows every error and warns about a
/// <c>switch</c> that misses one, and OpenAPI documents the status code of each.
/// </summary>
public closed record AddProductError(string Code, string Description) : Error(Code, Description);

[ErrorType(ErrorType.Validation)]
public sealed record ProductNameRequired() : AddProductError("Product.NameRequired", "A product needs a name.");

[ErrorType(ErrorType.Validation)]
public sealed record PriceMustBePositive() : AddProductError("Product.PriceMustBePositive", "A product needs a price above zero.");

/// <summary>
/// The error of a SKU that another product has. It is public, so the Storefront gets the SKU and not only the text.
/// </summary>
[PublicError]
[ErrorType(ErrorType.Conflict)]
public sealed record SkuTaken(string Sku) : AddProductError("Product.SkuTaken", $"A product with SKU {Sku} already exists.");
