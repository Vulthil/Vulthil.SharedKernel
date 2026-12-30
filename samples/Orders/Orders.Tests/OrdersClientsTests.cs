using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orders.Client;
using Orders.Endpoints;
using Orders.ExternalServices;
using Orders.Tests.Fixtures;
using Shouldly;
using Vulthil.Extensions.Testing;
using Vulthil.Results;

namespace Orders.Tests;

/// <summary>
/// The clients come from the OpenAPI document of the service, and call the real service here. So a test fails when the
/// document does not tell the truth about the service.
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
        var placed = await ordersClient.PlaceOrderAsync(new PlaceOrderRequest { Description = "Tea" }, CancellationToken);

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
    public async Task GetOrders_reads_the_orders_that_PlaceOrders_placed()
    {
        // Arrange
        await using var clients = CreateClients();
        var ordersClient = clients.GetRequiredService<OrdersClient>();

        // Act
        var placed = await ordersClient.PlaceOrdersAsync(new PlaceOrdersRequest { Descriptions = ["Tea", "Coffee"] }, CancellationToken);
        var orders = await ordersClient.GetOrdersAsync(CancellationToken);

        // Assert
        placed.IsSuccess.ShouldBeTrue();
        orders.Value.Orders.Select(order => order.Id).ShouldBe(placed.Value.Ids, ignoreOrder: true);
        orders.Value.Orders.Select(order => order.Description).ShouldBe(["Tea", "Coffee"], ignoreOrder: true);
    }

    [Fact]
    public async Task ChangeOrderDescription_changes_the_order()
    {
        // Arrange
        await using var clients = CreateClients();
        var ordersClient = clients.GetRequiredService<OrdersClient>();
        var placed = await ordersClient.PlaceOrderAsync(new PlaceOrderRequest { Description = "Tea" }, CancellationToken);

        // Act
        var changed = await ordersClient.ChangeOrderDescriptionAsync(placed.Value.Id, new ChangeOrderDescriptionRequest { Description = "Coffee" }, CancellationToken);

        // Assert
        changed.IsSuccess.ShouldBeTrue();
        (await ordersClient.GetOrderAsync(placed.Value.Id, CancellationToken)).Value.Description.ShouldBe("Coffee");
    }

    [Fact]
    public async Task ShipOrder_ships_the_order()
    {
        // Arrange
        await using var clients = CreateClients();
        var ordersClient = clients.GetRequiredService<OrdersClient>();
        var placed = await ordersClient.PlaceOrderAsync(new PlaceOrderRequest { Description = "Tea" }, CancellationToken);

        // Act
        var shipped = await ordersClient.ShipOrderAsync(placed.Value.Id, new ShipOrderRequest { Recipient = "Ada" }, CancellationToken);

        // Assert
        shipped.IsSuccess.ShouldBeTrue();
        (await ordersClient.GetOrderAsync(placed.Value.Id, CancellationToken)).Value.ShippedAtUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task CancelCheckout_cancels_the_checkout_that_CheckOutOrder_started()
    {
        // Arrange
        await using var clients = CreateClients();
        var ordersClient = clients.GetRequiredService<OrdersClient>();
        var placed = await ordersClient.PlaceOrderAsync(new PlaceOrderRequest { Description = "Tea" }, CancellationToken);

        // Act
        var checkedOut = await ordersClient.CheckOutOrderAsync(placed.Value.Id, new CheckOutOrderRequest { Recipient = "Ada" }, CancellationToken);
        var canceled = await ordersClient.CancelCheckoutAsync(placed.Value.Id, CancellationToken);

        // Assert
        checkedOut.IsSuccess.ShouldBeTrue();
        canceled.IsSuccess.ShouldBeTrue();
        var order = await Polling.WaitAsync(
            TimeSpan.FromSeconds(20),
            async () => (await ordersClient.GetOrderAsync(placed.Value.Id, CancellationToken))
                .Ensure(found => found.Checkout is CheckoutStatus.Canceled, Error.Conflict("Checkout.Open", "The checkout is still open.")),
            cancellationToken: CancellationToken);
        order.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ReceivePayment_returns_the_validation_error_of_the_service()
    {
        // Arrange
        await using var clients = CreateClients();
        var request = new ReceivePaymentRequest { Amount = 0m, OrderId = Guid.NewGuid(), PaymentId = "payment-1" };

        // Act
        var received = await clients.GetRequiredService<OrdersClient>().ReceivePaymentAsync(request, CancellationToken);

        // Assert
        received.IsFailure.ShouldBeTrue();
        received.Error.Type.ShouldBe(ErrorType.Validation);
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
        order.Error.Code.ShouldBe("Order.NotFound");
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
    public async Task GetStock_reads_the_stock_of_a_sku_with_a_space()
    {
        // Arrange
        HttpMock(GetStock.InventoryClientName)
            .On(HttpMethod.Get, "/stock/CUP%201")
            .RespondWithJson(HttpStatusCode.OK, """{ "sku": "CUP 1", "available": 7 }""");
        await using var clients = CreateClients();

        // Act
        var stock = await clients.GetRequiredService<OrdersClient>().GetStockAsync("CUP 1", CancellationToken);

        // Assert
        stock.Value.Available.ShouldBe(7);
    }

    [Fact]
    public async Task GetInProgress_reads_the_fulfillment_of_a_new_order()
    {
        // Arrange
        await using var clients = CreateClients();
        var placed = await clients.GetRequiredService<OrdersClient>().PlaceOrderAsync(new PlaceOrderRequest { Description = "Tea" }, CancellationToken);

        // Act
        var fulfillment = await Polling.WaitAsync(
            TimeSpan.FromSeconds(10),
            async () => (await clients.GetRequiredService<FulfillmentsClient>().GetInProgressAsync(CancellationToken))
                .Bind(found => found.SingleOrDefault(inProgress => inProgress.OrderId == placed.Value.Id)
                    .ToResult(Error.NotFound("Fulfillment.NotFound", "The fulfillment does not exist yet."))),
            cancellationToken: CancellationToken);

        // Assert
        fulfillment.IsSuccess.ShouldBeTrue();
        fulfillment.Value.Status.ShouldBeOfType<FulfillmentStatusInProgressStatus>();
    }

    [Fact]
    public async Task GetById_returns_the_error_of_the_service_for_an_unknown_fulfillment()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var fulfillment = await clients.GetRequiredService<FulfillmentsClient>().GetByIdAsync(Guid.NewGuid(), CancellationToken);

        // Assert
        fulfillment.IsFailure.ShouldBeTrue();
        fulfillment.Error.Type.ShouldBe(ErrorType.NotFound);
        fulfillment.Error.Code.ShouldBe("Fulfillment.NotFound");
    }

    private ServiceProvider CreateClients() => new ServiceCollection()
        .AddOrdersClients(new Uri("http://localhost"), client => client.ConfigurePrimaryHttpMessageHandler(() => Factory.Server.CreateHandler()))
        .BuildServiceProvider();
}
