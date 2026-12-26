using Vulthil.Results;

namespace Storefront.Api;

/// <summary>
/// The errors of adding a product, as the page sees them. The page handles a taken SKU by itself. Every other failure, such
/// as a Catalog that does not answer, stays a plain error that the page only shows.
/// </summary>
public union AddProductError(SkuTaken, Error);

/// <summary>
/// The Storefront's own copy of the public error record of the Catalog. The services share no assembly, so the name of
/// the record and the names of its properties are the contract.
/// </summary>
[PublicError]
[ErrorType(ErrorType.Conflict)]
public sealed record SkuTaken(string Sku) : Error("Product.SkuTaken", $"The SKU {Sku} is taken. Choose another one.");
