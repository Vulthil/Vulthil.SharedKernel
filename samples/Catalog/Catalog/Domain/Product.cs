using Catalog.Domain.Events;
using Vulthil.Results;
using Vulthil.SharedKernel.Primitives;

namespace Catalog.Domain;

public sealed class Product : AggregateRoot<ProductId>
{
    private Product(ProductId id, string sku, string name, decimal price, DateTimeOffset createdAtUtc)
        : base(id)
    {
        Sku = sku;
        Name = name;
        Price = price;
        CreatedAtUtc = createdAtUtc;
    }

    public string Sku { get; private set; }

    public string Name { get; private set; }

    public decimal Price { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public static Outcome<Product, AddProductError> Create(string sku, string name, decimal price, DateTimeOffset createdAtUtc)
    {
        var trimmedName = name.Trim();
        if (trimmedName.Length == 0)
        {
            return new ProductNameRequired();
        }

        if (price <= 0)
        {
            return new PriceMustBePositive();
        }

        var product = new Product(ProductId.New(), sku, trimmedName, price, createdAtUtc);
        product.Raise(new ProductAddedDomainEvent(product.Id));
        return product;
    }
}
