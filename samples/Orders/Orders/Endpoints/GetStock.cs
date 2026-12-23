using System.Net;
using System.Net.Http.Json;
using Orders.ExternalServices;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;

namespace Orders.Endpoints;

public static class GetStock
{
    public const string InventoryClientName = "inventory";

    public sealed record StockLevel(string Sku, int Available);

    [ErrorType(ErrorType.NotFound)]
    public sealed record UnknownSku(string Sku) : Error("Inventory.UnknownSku", $"The inventory has no SKU {Sku}.");

    public union StockError(UnknownSku, ServiceUnavailable);

    /// <summary>
    /// Calls the external inventory API through a named <see cref="HttpClient"/>. A 404 from the inventory becomes a
    /// not-found error, and any other failure an unavailable one.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapGet("stock/{sku}", async (string sku, IHttpClientFactory httpClientFactory, CancellationToken cancellationToken) =>
                {
                    var outcome = await GetStockAsync(httpClientFactory.CreateClient(InventoryClientName), sku, cancellationToken);
                    return outcome.ToIResult();
                })
                .WithName("GetStock");

        private static async Task<Outcome<StockLevel, StockError>> GetStockAsync(HttpClient inventory, string sku, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await inventory.GetAsync($"/stock/{Uri.EscapeDataString(sku)}", cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (StockError)new UnknownSku(sku);
                }

                response.EnsureSuccessStatusCode();
                var stock = await response.Content.ReadFromJsonAsync<StockLevel>(cancellationToken);
                if (stock is null)
                {
                    return (StockError)new ServiceUnavailable(InventoryClientName);
                }

                return stock;
            }
            catch (HttpRequestException)
            {
                return (StockError)new ServiceUnavailable(InventoryClientName);
            }
        }
    }
}
