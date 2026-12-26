using System.Net.Http.Json;
using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Storefront.Api;

public sealed class OrdersApi(HttpClient httpClient)
{
    public Task<Result<IReadOnlyList<OrderView>>> GetOrdersAsync(CancellationToken cancellationToken) =>
        httpClient.GetAsync("api/orders", cancellationToken)
            .ToResultAsync<OrderList>(cancellationToken)
            .MapAsync(list => list.Orders);

    public Task<Result<OrderView>> GetOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"api/orders/{orderId}", cancellationToken)
            .ToResultAsync<OrderView>(cancellationToken);

    public Task<Result<Guid>> PlaceOrderAsync(string description, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync("api/orders", new { description }, cancellationToken)
            .ToResultAsync<CreatedId>(cancellationToken)
            .MapAsync(created => created.Id);

    public Task<Result> ShipOrderAsync(Guid orderId, string recipient, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync($"api/orders/{orderId}/shipments", new { recipient }, cancellationToken)
            .ToResultAsync(cancellationToken);

    private sealed record OrderList(IReadOnlyList<OrderView> Orders);
}
