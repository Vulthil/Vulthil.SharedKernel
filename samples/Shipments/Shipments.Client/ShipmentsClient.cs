using System.Net.Http.Json;
using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Shipments.Client;

/// <summary>
/// Calls the endpoints of the Shipments API. The build makes the types of the requests and answers from the OpenAPI
/// document. The paths are written by hand, and the tests call each of them.
/// </summary>
public sealed class ShipmentsClient(HttpClient httpClient)
{
    public Task<Result<ShipmentDto>> GetShipmentAsync(Guid shipmentId, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"shipments/{shipmentId}", cancellationToken)
            .ToResultAsync<ShipmentDto>(cancellationToken);

    public Task<Result<IReadOnlyList<ShipmentDto>>> GetShipmentsByOrderAsync(Guid orderReference, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"shipments?orderReference={orderReference}", cancellationToken)
            .ToResultAsync<IReadOnlyList<ShipmentDto>>(cancellationToken);

    public Task<Result> RescheduleDeliveryAsync(Guid shipmentId, RescheduleDeliveryRequest request, CancellationToken cancellationToken) =>
        httpClient.PutAsJsonAsync($"shipments/{shipmentId}/estimated-delivery", request, cancellationToken)
            .ToResultAsync(cancellationToken);
}
