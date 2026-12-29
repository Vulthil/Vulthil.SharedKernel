using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Orders.Client;

/// <summary>
/// Calls the fulfillments controller of the Orders API.
/// </summary>
public sealed class FulfillmentsClient(HttpClient httpClient)
{
    public Task<Result<IReadOnlyList<FulfillmentDto>>> GetInProgressAsync(CancellationToken cancellationToken) =>
        httpClient.GetAsync("api/fulfillments/in-progress", cancellationToken)
            .ToResultAsync<IReadOnlyList<FulfillmentDto>>(cancellationToken);

    public Task<Result<FulfillmentDto>> GetFulfillmentAsync(Guid fulfillmentId, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"api/fulfillments/{fulfillmentId}", cancellationToken)
            .ToResultAsync<FulfillmentDto>(cancellationToken);
}
