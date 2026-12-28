using System.Net;
using System.Net.Http.Json;
using Orders.Application.Checkout;
using Orders.Application.Orders.GetById;
using Orders.Application.Orders.Place;
using Orders.Domain.Orders;
using Orders.Endpoints;
using Orders.Tests.Fixtures;
using Shouldly;
using Vulthil.Extensions.Testing;

namespace Orders.Tests;

public sealed class CheckoutBrokerTests(OrdersWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : OrdersTestCase(factory, testOutputHelper)
{
    [Fact]
    public async Task A_payment_that_arrives_over_RabbitMQ_completes_the_checkout()
    {
        // Arrange
        var placed = await Sender.SendAsync(new PlaceOrderCommand(Guid.NewGuid().ToString()), CancellationToken);
        var checkedOut = await Sender.SendAsync(new CheckOutOrderCommand(placed.Value, "Ada Lovelace"), CancellationToken);
        checkedOut.IsSuccess.ShouldBeTrue();

        // Act
        using var response = await Client.PostAsJsonAsync("api/payments", new ReceivePayment.Request($"payment-{placed.Value}", placed.Value, 499m), CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var completed = await Polling.WaitAsync(
            new PollingOptions(TimeSpan.FromSeconds(20)) { TimerTick = TimeSpan.FromMilliseconds(250) },
            async token => (await Sender.SendAsync(new GetOrderQuery(placed.Value), token)) is { IsSuccess: true, Value.Checkout: CheckoutStatus.Completed },
            CancellationToken);
        completed.IsSuccess.ShouldBeTrue();
    }
}
