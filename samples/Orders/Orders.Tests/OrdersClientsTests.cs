using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orders.Client;
using Orders.ExternalServices;
using Orders.Tests.Fixtures;
using Shouldly;
using Vulthil.Extensions.Testing;
using Vulthil.Results;

namespace Orders.Tests;

/// <summary>
/// The generated clients call the real service, so a test fails when the OpenAPI document or a generated type does not
/// match the JSON that the service sends.
/// </summary>
public sealed class OrdersClientsTests(OrdersWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : OrdersTestCase(factory, testOutputHelper)
{
    [Fact]
    public async Task GetOrder_reads_each_fulfillment_into_the_type_of_its_status()
    {
        // Arrange
        await using var clients = CreateClients();
        var ordersClient = clients.GetRequiredService<OrdersClient>();
        var placed = await ordersClient.PlaceOrderAsync(new PlaceOrderRequest("Tea"), CancellationToken);

        // Act
        var order = await Polling.WaitAsync(
            TimeSpan.FromSeconds(10),
            async () => (await ordersClient.GetOrderAsync(placed.Value.Id, CancellationToken))
                .Ensure(found => found.Fulfillments.Count > 0, Error.NotFound("Fulfillment.NotFound", "The fulfillment does not exist yet.")),
            cancellationToken: CancellationToken);

        // Assert
        order.IsSuccess.ShouldBeTrue();
        order.Value.Description.ShouldBe("Tea");
        order.Value.Checkout.ShouldBe(CheckoutStatus.None);
        order.Value.Fulfillments.ShouldHaveSingleItem().Status.ShouldBeOfType<FulfillmentStatusInProgressStatus>();
    }

    [Fact]
    public async Task GetOrder_returns_the_error_of_the_service_for_an_unknown_order()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var order = await clients.GetRequiredService<OrdersClient>().GetOrderAsync(Guid.NewGuid(), CancellationToken);

        // Assert
        order.IsFailure.ShouldBeTrue();
        order.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    [Fact]
    public async Task GetShippingQuote_reads_the_price_as_a_decimal()
    {
        // Arrange
        HttpMock<IShippingRatesClient>()
            .On(HttpMethod.Get, "/quotes/DK")
            .RespondWithJson(HttpStatusCode.OK, """{ "country": "DK", "price": 49.12345678901234567, "transitDays": 2 }""");
        await using var clients = CreateClients();

        // Act
        var quote = await clients.GetRequiredService<OrdersClient>().GetShippingQuoteAsync("DK", CancellationToken);

        // Assert
        quote.Value.Price.ShouldBe(49.12345678901234567m);
    }

    [Fact]
    public async Task The_controller_has_a_client_of_its_own()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var fulfillment = await clients.GetRequiredService<FulfillmentsClient>().GetFulfillmentAsync(Guid.NewGuid(), CancellationToken);

        // Assert
        fulfillment.IsFailure.ShouldBeTrue();
        fulfillment.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    private ServiceProvider CreateClients() => new ServiceCollection()
        .AddOrdersClients(new Uri("http://localhost"))
        .ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => Factory.Server.CreateHandler()))
        .BuildServiceProvider();
}
