using Microsoft.Extensions.DependencyInjection;
using Shipments.Client;
using Shipments.Messages;
using Shipments.Tests.Fixtures;
using Shouldly;
using Vulthil.Results;

namespace Shipments.Tests;

/// <summary>
/// The client comes from the OpenAPI document of the service, and calls the real service here. So a test fails when the
/// document does not tell the truth about the service.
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
    public async Task GetShipment_returns_the_error_of_the_service_for_an_unknown_shipment()
    {
        // Arrange
        await using var clients = CreateClients();

        // Act
        var shipment = await clients.GetRequiredService<ShipmentsClient>().GetShipmentAsync(Guid.NewGuid(), CancellationToken);

        // Assert
        shipment.IsFailure.ShouldBeTrue();
        shipment.Error.Type.ShouldBe(ErrorType.NotFound);
        shipment.Error.Code.ShouldBe("Shipment.NotFound");
    }

    [Fact]
    public async Task RescheduleDelivery_returns_the_error_of_the_service_for_an_unknown_shipment()
    {
        // Arrange
        await using var clients = CreateClients();
        var request = new RescheduleDeliveryRequest { EstimatedDeliveryUtc = DateTimeOffset.UtcNow.AddDays(1) };

        // Act
        var result = await clients.GetRequiredService<ShipmentsClient>().RescheduleDeliveryAsync(Guid.NewGuid(), request, CancellationToken);

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.Error.Type.ShouldBe(ErrorType.NotFound);
        result.Error.Code.ShouldBe("Shipment.NotFound");
    }

    private ServiceProvider CreateClients() => new ServiceCollection()
        .AddShipmentsClients(new Uri("http://localhost"), client => client.ConfigurePrimaryHttpMessageHandler(() => Factory.Server.CreateHandler()))
        .BuildServiceProvider();
}
