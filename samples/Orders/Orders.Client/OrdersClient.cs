using System.Net.Http.Json;
using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Orders.Client;

/// <summary>
/// Calls the endpoints of the Orders API, except those of the fulfillments. The build makes the types of the requests and
/// answers from the OpenAPI document. The paths are written by hand, and the tests call each of them.
/// </summary>
public sealed class OrdersClient(HttpClient httpClient)
{
    public Task<Result<GetOrdersResponse>> GetOrdersAsync(CancellationToken cancellationToken) =>
        httpClient.GetAsync("api/orders", cancellationToken)
            .ToResultAsync<GetOrdersResponse>(cancellationToken);

    public Task<Result<OrderDto>> GetOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"api/orders/{orderId}", cancellationToken)
            .ToResultAsync<OrderDto>(cancellationToken);

    public Task<Result<PlaceOrderResponse>> PlaceOrderAsync(PlaceOrderRequest request, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync("api/orders", request, cancellationToken)
            .ToResultAsync<PlaceOrderResponse>(cancellationToken);

    public Task<Result<PlaceOrdersResponse>> PlaceOrdersAsync(PlaceOrdersRequest request, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync("api/orders/batch", request, cancellationToken)
            .ToResultAsync<PlaceOrdersResponse>(cancellationToken);

    public Task<Result> ChangeOrderDescriptionAsync(Guid orderId, ChangeOrderDescriptionRequest request, CancellationToken cancellationToken) =>
        httpClient.PutAsJsonAsync($"api/orders/{orderId}", request, cancellationToken)
            .ToResultAsync(cancellationToken);

    public Task<Result> ShipOrderAsync(Guid orderId, ShipOrderRequest request, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync($"api/orders/{orderId}/shipments", request, cancellationToken)
            .ToResultAsync(cancellationToken);

    public Task<Result> CheckOutOrderAsync(Guid orderId, CheckOutOrderRequest request, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync($"api/orders/{orderId}/checkout", request, cancellationToken)
            .ToResultAsync(cancellationToken);

    public Task<Result> CancelCheckoutAsync(Guid orderId, CancellationToken cancellationToken) =>
        httpClient.DeleteAsync($"api/orders/{orderId}/checkout", cancellationToken)
            .ToResultAsync(cancellationToken);

    public Task<Result> ReceivePaymentAsync(ReceivePaymentRequest request, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync("api/payments", request, cancellationToken)
            .ToResultAsync(cancellationToken);

    public Task<Result<ShippingQuote>> GetShippingQuoteAsync(string country, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"api/shipping-quotes/{Uri.EscapeDataString(country)}", cancellationToken)
            .ToResultAsync<ShippingQuote>(cancellationToken);

    public Task<Result<GetStockStockLevel>> GetStockAsync(string sku, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"api/stock/{Uri.EscapeDataString(sku)}", cancellationToken)
            .ToResultAsync<GetStockStockLevel>(cancellationToken);
}
