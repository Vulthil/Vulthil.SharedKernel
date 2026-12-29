# Vulthil.SharedKernel.Http

[![NuGet](https://img.shields.io/nuget/v/Vulthil.SharedKernel.Http)](https://www.nuget.org/packages/Vulthil.SharedKernel.Http)

Turns the HTTP answers of a `Vulthil.SharedKernel.Api` service back into `Result` and `Outcome` values. It generates typed
clients from an OpenAPI document, and it works with a plain `HttpClient` too. It needs only `Vulthil.Results`.

## Install

`dotnet add package Vulthil.SharedKernel.Http`

## Generate clients

Add the OpenAPI document of the service to the project file. Add the package `Microsoft.Extensions.Http` for the
registration:

```xml
<ItemGroup>
  <OpenApiClient Include="Catalog.json" />
</ItemGroup>
```

```csharp
builder.Services.AddCatalogClients(new Uri("https://catalog"));

Result<ProductDto> product = await productsClient.GetProductAsync(id, cancellationToken);
```

Each build writes the clients, their types and the registration. You write no methods by hand.

## Read an answer

```csharp
Result<OrderDto> order = await httpClient.GetAsync($"orders/{id}", cancellationToken)
    .ToResultAsync<OrderDto>(cancellationToken);
```

The error that the service answered with comes back with its code, description, field and type. A service that does not
answer gives an error too, not an exception.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
