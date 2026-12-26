using System.Net.Http.Json;
using Vulthil.Results;
using Vulthil.SharedKernel.Http;

namespace Storefront.Api;

public sealed class CatalogApi(HttpClient httpClient)
{
    public Task<Result<IReadOnlyList<ProductView>>> SearchAsync(string term, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"search/products?term={Uri.EscapeDataString(term)}", cancellationToken)
            .ToResultAsync<IReadOnlyList<ProductView>>(cancellationToken);

    public Task<Outcome<CreatedId, AddProductError>> AddProductAsync(string sku, string name, decimal price, CancellationToken cancellationToken) =>
        httpClient.PostAsJsonAsync("products", new { sku, name, price }, cancellationToken)
            .ToOutcomeAsync<CreatedId, AddProductError>(error => error, cancellationToken);
}
