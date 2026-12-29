using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shop.Client;
using Vulthil.Results;
using Vulthil.xUnit;
using Warehouse.Client;
using ProductsClient = Shop.Client.ProductsClient;

namespace Vulthil.SharedKernel.Http.Generator.Tests;

/// <summary>
/// Calls the clients that the generator makes from <c>Shop.json</c> and <c>Warehouse.json</c> when this project builds.
/// </summary>
public sealed class GeneratedClientTests : BaseUnitTestCase
{
    private const string Id = "0197a1b2-0000-7000-8000-000000000001";

    private readonly StubHandler _service = new();
    private readonly Lazy<ServiceProvider> _services;

    public GeneratedClientTests() => _services = new(() => CreateServices("https://shop.test"));

    private OrdersClient Orders => _services.Value.GetRequiredService<OrdersClient>();

    private ProductsClient Products => _services.Value.GetRequiredService<ProductsClient>();

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_services.IsValueCreated)
        {
            await _services.Value.DisposeAsync();
        }

        _service.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AnAnswerComesBackWithAllItsTypes()
    {
        // Arrange
        _service.Body = $$"""
            {
              "id": "{{Id}}",
              "checkout": "in-progress",
              "shippedAtUtc": null,
              "lines": [{ "sku": "CUP-1", "amount": 2, "price": "12.50" }],
              "size": 3,
              "labels": { "gift": "yes" },
              "address": { "city": "Odense" },
              "status": { "changedAtUtc": "2026-01-02T03:04:05Z", "carrier": "Ship & Co", "$type": "Sent" },
              "replaces": null
            }
            """;

        // Act
        var result = await Orders.GetOrderAsync(Guid.Parse(Id), CancellationToken);

        // Assert
        var order = result.Value;
        order.Id.ShouldBe(Guid.Parse(Id));
        order.Checkout.ShouldBe(CheckoutStatus.InProgress);
        order.ShippedAtUtc.ShouldBeNull();
        order.Lines.ShouldBe([new LineDto { Sku = "CUP-1", Amount = 2, Price = 12.50m }]);
        order.Size.ShouldBe(3);
        order.Labels["gift"].ShouldBe("yes");
        order.Address.City.ShouldBe("Odense");
        order.Status.ShouldBe(new FulfillmentStatusSent { ChangedAtUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), Carrier = "Ship & Co" });
        order.Replaces.ShouldBeNull();
    }

    [Fact]
    public async Task ACaseThatTheClientDoesNotKnowComesBackAsTheBaseRecord()
    {
        // Arrange
        _service.Body = """{ "kind": "crate", "weight": 4.5, "nails": 12 }""";

        // Act
        var result = await Products.GetPackagingAsync("CUP-1", CancellationToken);

        // Assert
        result.Value.ShouldBe(new Packaging { Weight = 4.5 });
    }

    [Fact]
    public async Task ACaseHasThePropertiesOfTheBaseRecordToo()
    {
        // Arrange
        _service.Body = """{ "weight": 4.5, "height": 7, "kind": "box" }""";

        // Act
        var result = await Products.GetPackagingAsync("CUP-1", CancellationToken);

        // Assert
        result.Value.ShouldBe(new PackagingBox { Weight = 4.5, Height = 7 });
    }

    [Fact]
    public async Task TheRequestSaysWhichCaseItHas()
    {
        // Act
        await Products.SetPackagingAsync("CUP-1", new PackagingBag { Weight = 0.5, IsPaper = true }, CancellationToken);

        // Assert
        _service.Address.ShouldBe("PUT /products/CUP-1/packaging");
        _service.RequestBody.ShouldBe("""{"kind":"bag","isPaper":true,"weight":0.5}""");
    }

    [Fact]
    public async Task ThePartsOfTheAddressAreEscaped()
    {
        // Act
        await Products.GetProductAsync("a/b ?c&d", CancellationToken);

        // Assert
        _service.Address.ShouldBe("GET /products/a%2Fb%20%3Fc%26d");
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task AValueThatWouldChangeThePathIsRefused(string sku)
    {
        // Act
        var call = () => Products.GetProductAsync(sku, CancellationToken);

        // Assert
        await call.ShouldThrowAsync<ArgumentException>();
        _service.Address.ShouldBeNull();
    }

    [Fact]
    public async Task OnlyTheGivenQueryValuesAreSent()
    {
        // Arrange
        _service.Body = "[]";

        // Act
        await Orders.GetOrdersAsync("tenant 7", cancellationToken: CancellationToken);

        // Assert
        _service.Address.ShouldBe("GET /api/orders");
        _service.RequestHeaders!.GetValues("X-Tenant").ShouldBe(["tenant 7"]);
    }

    [Fact]
    public async Task AQueryHasTheSameTextAsTheJson()
    {
        // Arrange
        _service.Body = "[]";
        var placedAfter = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1));

        // Act
        await Orders.GetOrdersAsync("7", CheckoutStatus.InProgress, ["a&b", "c"], placedAfter, archived: true, pageSize: 20, CancellationToken);

        // Assert
        _service.Address.ShouldBe("GET /api/orders?status=in-progress&tags=a%26b&tags=c&placedAfter=2026-01-02T03%3A04%3A05%2B01%3A00&archived=true&page-size=20");
    }

    [Fact]
    public async Task ABodyLeavesOutWhatTheCallerDidNotGive()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.Created;
        _service.Body = $$"""{ "id": "{{Id}}" }""";

        // Act
        var result = await Orders.PlaceOrderAsync(new PlaceOrderRequest { Description = "Cups", DeliverOn = new DateOnly(2026, 1, 2) }, CancellationToken);

        // Assert
        result.Value.Id.ShouldBe(Guid.Parse(Id));
        _service.Address.ShouldBe("POST /api/orders");
        _service.RequestBody.ShouldBe("""{"description":"Cups","deliverOn":"2026-01-02"}""");
    }

    [Fact]
    public async Task AnEndpointWithoutAnIdHasANameFromItsPath()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.Accepted;

        // Act
        var result = await Orders.PatchByIdLinesAsync(Guid.Parse(Id), cancellationToken: CancellationToken);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        _service.Address.ShouldBe($"PATCH /api/orders/{Id}/lines");
        _service.RequestBody.ShouldBeNull();
    }

    [Fact]
    public async Task AFailedAnswerIsAFailedResult()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.NotFound;
        _service.Body = """{"title":"Not Found","status":404,"detail":"There is no such order.","errors":{"":["There is no such order."]},"errorCodes":{"":["Order.NotFound"]}}""";

        // Act
        var result = await Orders.GetOrderAsync(Guid.Parse(Id), CancellationToken);

        // Assert
        result.Error.ShouldBe(Error.NotFound("Order.NotFound", "There is no such order."));
    }

    [Fact]
    public async Task APublicErrorComesBackAsItsRecord()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.Conflict;
        _service.Body = """
            {
              "status": 409,
              "detail": "The SKU CUP-1 is taken.",
              "errors": { "Sku": ["The SKU CUP-1 is taken."] },
              "errorCodes": { "Sku": ["Product.SkuTaken"] },
              "errorData": { "$type": "SkuTaken", "sku": "CUP-1" }
            }
            """;

        // Act
        var outcome = await Products.AddProductAsync(new ProductDto { Sku = "CUP-1" }, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new AddProductError.SkuTaken("Product.SkuTaken", "The SKU CUP-1 is taken.", ErrorType.Conflict) { Sku = "CUP-1", Field = "Sku" });
    }

    [Fact]
    public async Task AnyOtherErrorKeepsWhatTheServiceSaid()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.Forbidden;
        _service.Body = """{"status":403,"detail":"Not your order.","errors":{"Id":["Not your order."]},"errorCodes":{"Id":["Order.Forbidden"]}}""";

        // Act
        var outcome = await Orders.CancelOrderAsync(Guid.Parse(Id), CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new CancelOrderError.Other(Error.Forbidden("Order.Forbidden", "Not your order.") with { Field = "Id" }));
    }

    [Fact]
    public async Task ASuccessWithoutABodyIsASuccessfulOutcome()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.NoContent;

        // Act
        var outcome = await Orders.CancelOrderAsync(Guid.Parse(Id), CancellationToken);

        // Assert
        outcome.IsSuccess.ShouldBeTrue();
        _service.Address.ShouldBe($"DELETE /api/orders/{Id}");
    }

    [Theory]
    [InlineData("https://shop.test/v2")]
    [InlineData("https://shop.test/v2/")]
    public async Task ThePathOfTheBaseAddressStays(string baseAddress)
    {
        // Arrange
        await using var services = CreateServices(baseAddress);

        // Act
        await services.GetRequiredService<ProductsClient>().GetProductAsync("CUP-1", CancellationToken);

        // Assert
        _service.Address.ShouldBe("GET /v2/products/CUP-1");
    }

    [Fact]
    public async Task ClientsOfTwoServicesCanHaveTheSameName()
    {
        // Arrange
        await using var services = new ServiceCollection()
            .AddShopClients(new Uri("https://shop.test/shop"), client => client.ConfigurePrimaryHttpMessageHandler(() => _service))
            .AddWarehouseClients(new Uri("https://shop.test/warehouse"), client => client.ConfigurePrimaryHttpMessageHandler(() => _service))
            .BuildServiceProvider();

        // Act
        await services.GetRequiredService<ProductsClient>().GetProductAsync("CUP-1", CancellationToken);
        var shopAddress = _service.Address;
        await services.GetRequiredService<Warehouse.Client.ProductsClient>().RemoveProductAsync("CUP-1", CancellationToken);

        // Assert
        shopAddress.ShouldBe("GET /shop/products/CUP-1");
        _service.Address.ShouldBe("DELETE /warehouse/products/CUP-1");
    }

    private ServiceProvider CreateServices(string baseAddress) => new ServiceCollection()
        .AddShopClients(new Uri(baseAddress), client => client.ConfigurePrimaryHttpMessageHandler(() => _service))
        .BuildServiceProvider();
}
