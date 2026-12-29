# Vulthil.SharedKernel.Http

Use `Vulthil.SharedKernel.Http` in the callers of an API that answers with `Vulthil.SharedKernel.Api`.

## When to use

- Calling such an API with `HttpClient`, and handling its errors as `Result` or `Outcome`
- Building a typed client for other teams, with the errors of the API as records

The package needs only `Vulthil.Results`, so it also works in a console, desktop or browser application. It is not a client
generator, and it does not send requests. For a client whose types come from an OpenAPI document, see
[Make a client from the document](vulthil-sharedkernel-api.md#make-a-client-from-the-document).

## Pattern

- Write one class for each API, with one method for each endpoint
- Call `ToResultAsync` or `ToOutcomeAsync` directly on the request, so a failed connection becomes an error too

## Usage

### Read a result

```csharp
public sealed class OrdersClient(HttpClient httpClient)
{
    public Task<Result<OrderDto>> GetAsync(Guid id, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"orders/{id}", cancellationToken)
            .ToResultAsync<OrderDto>(cancellationToken);
}
```

```csharp
// In Program.cs
builder.Services.AddHttpClient<OrdersClient>(client => client.BaseAddress = new Uri("https://orders"));
```

A failed answer gives the error that the service answered with. A service that does not answer gives an error with a code
from `HttpErrors`, such as `Http.Timeout`.

### Read an outcome

```csharp
[PublicError]
[ErrorType(ErrorType.NotFound)]
public sealed record UnknownSku(string Sku) : StockError("Inventory.UnknownSku", $"There is no SKU {Sku}.");

Outcome<StockLevel, StockError> outcome = await httpClient.GetAsync($"stock/{sku}", cancellationToken)
    .ToOutcomeAsync<StockLevel, StockError>(error => new InventoryUnavailable(), cancellationToken);
```

`UnknownSku` comes back with its `Sku`. The function chooses the error for every failure that is not a public record of
`StockError`, such as a timeout.

### JSON options

Each method that reads a value or an error record has an overload with `JsonSerializerOptions`. Use it when the API does not
have the default JSON options of ASP.NET Core. The other overloads use `JsonSerializerOptions.Web`.

See [Result Pattern — Reading HTTP Responses](../result-pattern.md#reading-http-responses) for every rule.
