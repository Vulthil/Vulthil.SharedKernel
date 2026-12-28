using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Orders.Application.Orders;
using Orders.Application.Orders.Place;
using Orders.Application.Shipping;
using Orders.Domain.Orders;
using Orders.Endpoints;
using Orders.Tests.Fixtures;
using Shouldly;
using Vulthil.Extensions.Testing;
using Vulthil.Messaging.TestHarness;
using Vulthil.SharedKernel.Application.Messaging;
using Vulthil.xUnit;

namespace Orders.Tests;

/// <summary>
/// Drives the checkout saga through the endpoints: the outbox, the bus and Varig's store on PostgreSQL are the real ones.
/// The harness stands in for the broker, because no queue of the Shipments service exists in this test run.
/// </summary>
public sealed class CheckoutTests(HarnessWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : BaseIntegrationTestCase<Program>(factory, testOutputHelper), IClassFixture<HarnessWebApplicationFactory>
{
    private static readonly PollingOptions Polling20Seconds = new(TimeSpan.FromSeconds(20)) { TimerTick = TimeSpan.FromMilliseconds(250) };

    private ITestHarness Harness => ScopedServices.GetRequiredService<ITestHarness>();

    private InMemoryPaymentProvider PaymentProvider => ScopedServices.GetRequiredService<InMemoryPaymentProvider>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_order_that_is_checked_out_and_paid_ships_whichever_comes_first(bool paymentFirst)
    {
        // Arrange
        var orderId = await PlaceOrderAsync();

        // Act
        if (paymentFirst)
        {
            await PayAsync(orderId);
            await CheckOutAsync(orderId);
        }
        else
        {
            await CheckOutAsync(orderId);
            await PayAsync(orderId);
        }

        // Assert
        await WaitUntilAsync(() => Task.FromResult(Harness.Sent<CreateShipment>().Any(sent => sent.Message.OrderReference == orderId)));
        var sent = Harness.Sent<CreateShipment>().Single(captured => captured.Message.OrderReference == orderId);
        sent.Message.Recipient.ShouldBe("Ada Lovelace");
        sent.DestinationAddress.ShouldBe(new Uri("queue:shipment-commands"));
        sent.Envelope.MessageId.ShouldBe($"{orderId}:create-shipment");

        var order = await GetOrderAsync(orderId);
        order.Checkout.ShouldBe(CheckoutStatus.Completed);
        order.ShippedAtUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_payment_that_comes_after_the_cancellation_is_given_back()
    {
        // Arrange
        var orderId = await PlaceOrderAsync();
        await CheckOutAsync(orderId);

        // Act
        using var response = await Client.DeleteAsync($"api/orders/{orderId}/checkout", CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitUntilAsync(async () => (await GetOrderAsync(orderId)).Checkout is CheckoutStatus.Canceled);
        await PayAsync(orderId);

        // Assert
        await WaitUntilAsync(() => Task.FromResult(PaymentProvider.Refunds.Any(refund => refund.PaymentId == PaymentIdOf(orderId))));
        Harness.Sent<CreateShipment>().ShouldNotContain(sent => sent.Message.OrderReference == orderId);
    }

    [Fact]
    public async Task An_order_in_checkout_cannot_be_shipped_by_hand()
    {
        // Arrange
        var orderId = await PlaceOrderAsync();
        await CheckOutAsync(orderId);

        // Act
        using var response = await Client.PostAsJsonAsync($"api/orders/{orderId}/shipments", new ShipOrder.Request("Ada"), CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_second_checkout_answers_a_conflict()
    {
        // Arrange
        var orderId = await PlaceOrderAsync();
        await CheckOutAsync(orderId);

        // Act
        using var response = await Client.PostAsJsonAsync($"api/orders/{orderId}/checkout", new CheckOutOrder.Request("Ada"), CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_payment_without_an_amount_answers_a_validation_problem()
    {
        // Act
        using var response = await Client.PostAsJsonAsync("api/payments", new ReceivePayment.Request("payment-1", Guid.NewGuid(), 0m), CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static string PaymentIdOf(Guid orderId) => $"payment-{orderId}";

    private async Task<Guid> PlaceOrderAsync()
    {
        var placed = await ScopedServices.GetRequiredService<ISender>().SendAsync(new PlaceOrderCommand(Guid.NewGuid().ToString()), CancellationToken);
        placed.IsSuccess.ShouldBeTrue();
        return placed.Value;
    }

    private async Task CheckOutAsync(Guid orderId)
    {
        using var response = await Client.PostAsJsonAsync($"api/orders/{orderId}/checkout", new CheckOutOrder.Request("Ada Lovelace"), CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private async Task PayAsync(Guid orderId)
    {
        using var response = await Client.PostAsJsonAsync("api/payments", new ReceivePayment.Request(PaymentIdOf(orderId), orderId, 499m), CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private async Task<OrderDto> GetOrderAsync(Guid orderId) =>
        await (await Client.GetAsync($"api/orders/{orderId}", CancellationToken)).GetResponseAsync<OrderDto>(CancellationToken);

    private async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var reached = await Polling.WaitAsync(Polling20Seconds, _ => condition(), CancellationToken);
        reached.IsSuccess.ShouldBeTrue();
    }
}
