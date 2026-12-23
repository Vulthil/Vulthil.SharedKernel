using Catalog.Domain;
using Catalog.Domain.Events;
using Shouldly;
using Vulthil.xUnit;

namespace Catalog.Tests;

public sealed class ProductTests : BaseUnitTestCase
{
    [Fact]
    public void Create_raises_ProductAddedDomainEvent()
    {
        // Act
        var outcome = Product.Create("ABC-1234", " Espresso cup ", 12.5m, DateTimeOffset.UnixEpoch);

        // Assert
        var product = outcome.Value.ShouldBeOfType<Product>();
        product.Name.ShouldBe("Espresso cup");
        product.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<ProductAddedDomainEvent>().ProductId.ShouldBe(product.Id);
    }

    [Fact]
    public void Create_with_a_price_of_zero_fails()
    {
        // Act
        var outcome = Product.Create("ABC-1234", "Espresso cup", 0m, DateTimeOffset.UnixEpoch);

        // Assert
        outcome.Error.ShouldBe(new PriceMustBePositive());
    }
}
