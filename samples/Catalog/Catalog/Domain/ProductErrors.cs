using Vulthil.Results;

namespace Catalog.Domain;

public static class ProductErrors
{
    public static readonly Error InvalidSku =
        Error.Validation("Product.InvalidSku", "A SKU is three capital letters, a dash and four digits, for example ABC-1234.");
}
