using Microsoft.Extensions.DependencyInjection;
using Shipments.Client;
using Shipments.Messages;
using Shipments.Tests.Fixtures;
using Shouldly;
using Vulthil.Results;

namespace Shipments.Tests;

/// <summary>
/// The generated client calls the real service, so a test fails when the OpenAPI document or a generated type does not
/// match the JSON that the service sends.
/// </summary>
public sealed class ShipmentsClientTests(HarnessWebApplicationFactory factory, ITestOutputHelper testOutputHelper)
    : HarnessTestCase(factory, testOutputHelper)
{
    private static readonly DateTimeOffset Estimate = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetShipmentsByOrder_reads_the_shipments_of_the_order()
    {
        // Arrange
        var orderReference = Guid.NewGuid();
        Harness.Respond<GetDeliveryEstimate, DeliveryEstimate>(_ => new DeliveryEstimate(Estimate));
        await SendCreateShipmentAsync(new CreateShipment(orderReference, "Ada"));
        await using var clients = CreateClients();

        // Act
        var shipments = await clients.GetRequiredService<ShipmentsClient>().GetShipmentsByOrderAsync(orderReference, CancellationToken);

        // Assert
        shipments.IsSuccess.ShouldBeTrue();
        var shipment = shipments.Value.ShouldHaveSingleItem();
        shipment.OrderReference.ShouldBe(orderReference);
        shipment.Recipient.ShouldBe("Ada");
        shipment.EstimatedDeliveryUtc.ShouldBe(Estimate);
    }

    [Fact]
    public async Task RescheduleDelivery_returns_the_error_of_the_service_for_an_unknown_shipment()
    {
        // Arrange
        await using var clients = CreateClients();
        var request = new RescheduleDeliveryRequest(DateTimeOffset.UtcNow.AddDays(1));

        // Act
        var result = await clients.GetRequiredService<ShipmentsClient>().RescheduleDeliveryAsync(Guid.NewGuid(), request, CancellationToken);

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.NotFound);
    }

    private ServiceProvider CreateClients() => new ServiceCollection()
        .AddShipmentsClient(new Uri("http://localhost"))
        .ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => Factory.Server.CreateHandler()))
        .BuildServiceProvider();
}
