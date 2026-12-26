using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Storefront.Api;

public sealed class ShipmentsApi(HttpClient httpClient)
{
    public Task<Result<IReadOnlyList<ShipmentView>>> GetShipmentsAsync(Guid orderId, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"shipments?orderReference={orderId}", cancellationToken)
            .ToResultAsync<IReadOnlyList<ShipmentView>>(cancellationToken);
}
