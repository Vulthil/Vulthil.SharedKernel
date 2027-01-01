using Catalog.Client;
using Catalog.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Vulthil.Extensions.Testing;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Catalog.Tests;

/// <summary>
/// The clients come from the OpenAPI document of the service, and call the real service here. So a test fails when the
/// document does not tell the truth about the service.
/// </summary>
public sealed class CatalogClientsTests(CatalogWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<CatalogWebApplicationFactory>
{
    [Fact]
    public async Task SearchProducts_finds_the_product_that_AddProduct_added()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var added = await clients.GetRequiredService<ProductsClient>()
            .AddProductAsync(new AddProductRequest { Sku = "JUG-0001", Name = "Milk jug", Price = 12.5m }, CancellationToken);

        // Assert
        var productId = added.Value.ShouldBeOfType<AddProductResponse>().Id;
        var found = await Polling.WaitAsync(
            TimeSpan.FromSeconds(30),
            async () => (await clients.GetRequiredService<SearchClient>().SearchProductsAsync("milk", CancellationToken))
                .Ensure(products => products.Count > 0, Error.NotFound("Search.NotIndexed", "The product is not indexed yet.")),
            cancellationToken: CancellationToken);
        found.Value.ShouldHaveSingleItem().ShouldBe(new ProductSearchResult { ProductId = productId, Sku = "JUG-0001", Name = "Milk jug", Price = 12.5m });
    }

    [Fact]
    public async Task AddProduct_returns_the_public_error_of_the_service_with_its_sku()
    {
        // Arrange
        await using var clients = CreateClients();
        var productsClient = clients.GetRequiredService<ProductsClient>();
        var request = new AddProductRequest { Sku = "PAN-0001", Name = "Pan", Price = 30m };
        (await productsClient.AddProductAsync(request, CancellationToken)).IsSuccess.ShouldBeTrue();

        // Act
        var second = await productsClient.AddProductAsync(request, CancellationToken);

        // Assert
        second.Error.ShouldBe(new AddProductError.SkuTaken("Product.SkuTaken", "A product with SKU PAN-0001 already exists.", ErrorType.Conflict) { Sku = "PAN-0001" });
    }

    [Fact]
    public async Task AddProduct_returns_the_validation_error_of_the_service()
    {
        // Arrange
        await using var clients = CreateClients();
        var request = new AddProductRequest { Sku = "PAN-0002", Name = "", Price = 30m };

        // Act
        var outcome = await clients.GetRequiredService<ProductsClient>().AddProductAsync(request, CancellationToken);

        // Assert
        outcome.Error.Type.ShouldBe(ErrorType.Validation);
    }

    [Fact]
    public async Task GetProduct_returns_the_error_of_the_service_for_an_unknown_product()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var product = await clients.GetRequiredService<ProductsClient>().GetProductAsync(Guid.NewGuid(), CancellationToken);

        // Assert
        product.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    private ServiceProvider CreateClients() => new ServiceCollection()
        .AddCatalogClients(new Uri("http://localhost"), client => client.ConfigurePrimaryHttpMessageHandler(() => Factory.Server.CreateHandler()))
        .BuildServiceProvider();
}
