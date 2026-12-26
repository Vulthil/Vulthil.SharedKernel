# Vulthil.SharedKernel.Http

[![NuGet](https://img.shields.io/nuget/v/Vulthil.SharedKernel.Http)](https://www.nuget.org/packages/Vulthil.SharedKernel.Http)

Turns the HTTP answers of a `Vulthil.SharedKernel.Api` service back into `Result` and `Outcome` values. It works with a
plain `HttpClient` and needs only `Vulthil.Results`. It is not a client generator.

## Install

`dotnet add package Vulthil.SharedKernel.Http`

## Use

```csharp
Result<OrderDto> order = await httpClient.GetAsync($"orders/{id}", cancellationToken)
    .ToResultAsync<OrderDto>(cancellationToken);
```

The error that the service answered with comes back with its code, description, field and type. A service that does not
answer gives an error too, not an exception.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
