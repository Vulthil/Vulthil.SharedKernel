# Vulthil.SharedKernel.Http

Use `Vulthil.SharedKernel.Http` in the callers of an API that answers with `Vulthil.SharedKernel.Api`.

## When to use

- Generating typed clients from the OpenAPI document of an API, for your own services or as a package for other teams
- Calling such an API with `HttpClient`, and handling its errors as `Result` or `Outcome`

The package needs only `Vulthil.Results`, so it also works in a console, desktop or browser application.

## Pattern

- Let the build generate the clients from the document, so you write no methods and no types
- Without a document, write one class for each API, and call `ToResultAsync` or `ToOutcomeAsync` directly on the request, so
  a failed connection becomes an error too

## Usage

### Generate clients from an OpenAPI document

Add the document to the project as an `OpenApiClient` item. Without such an item, the generator does nothing.

```xml
<ItemGroup>
  <OpenApiClient Include="Catalog.json" />
</ItemGroup>

<ItemGroup>
  <PackageReference Include="Vulthil.SharedKernel.Http" />
  <PackageReference Include="Microsoft.Extensions.Http" />
</ItemGroup>
```

The name of the file is the name of the service, and the clients are in the root namespace of the project. Both can be
different:

```xml
<OpenApiClient Include="openapi.json" Name="Catalog" Namespace="Shop.Catalog" />
```

Register the clients and use them:

```csharp
// In Program.cs
builder.Services.AddCatalogClients(new Uri("https://catalog"));
```

```csharp
public sealed class ProductPage(ProductsClient products)
{
    public Task<Result<ProductDto>> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        products.GetProductAsync(id, cancellationToken);
}
```

- **Clients:** each tag of the document is one client. The endpoints with the tag `Products` are in `ProductsClient`. For an
  endpoint with several tags, only the first one counts. Endpoints without a tag are in a client with the name of the
  service, here `CatalogClient`.
- **Methods:** the name comes from the operation id, which `WithName("GetProduct")` sets. Without one, it comes from the verb
  and the path: `GET /products/{id}` is `GetByIdAsync`.
- **Answers:** each method returns a `Result`, or an `Outcome` when the document has [public errors](#errors). A method
  never throws for an answer that failed, or for a service that does not answer.
- **Registration:** `Add{Name}Clients` registers all clients of the document. It exists only in a project that references
  `Microsoft.Extensions.Http`. An optional function changes the HTTP client of each one:

```csharp
builder.Services.AddCatalogClients(new Uri("https://catalog"), client => client.AddStandardResilienceHandler());
```

To see the generated code, open **Dependencies > Analyzers** in Visual Studio, or set `EmitCompilerGeneratedFiles` to `true`.

#### A service in the same solution

A service with `Vulthil.SharedKernel.Api` can
[write its document in each build](vulthil-sharedkernel-api.md#write-the-openapi-document-in-a-build). Point to that file, and
reference the service for the build order only:

```xml
<ItemGroup>
  <OpenApiClient Include="../Catalog/obj/Catalog.json" />
</ItemGroup>

<ItemGroup>
  <ProjectReference Include="../Catalog/Catalog.csproj" ReferenceOutputAssembly="false" PrivateAssets="all" />
</ItemGroup>
```

A changed endpoint then changes the client in the same build, and code that uses it wrong does not compile. For a client in
NuGet, pack this project. The application that installs it needs no document and no generator.

#### Errors

For an endpoint whose document has [public errors](../result-pattern.md#read-an-outcome), the client has one record for all
its errors. Each public error is a nested record with its own properties, and `Other` is every other error:

```csharp
var message = await products.AddProductAsync(request, cancellationToken) switch
{
    AddProductResponse added => $"Added {added.Id}.",
    AddProductError.SkuTaken taken => $"{taken.Sku} is taken.",
    AddProductError.Other other => other.Description,
    ValidationError invalid => invalid.Description,
};
```

- The code, the description and the type of an error are always the ones that the service sent.
- On .NET 11, `Outcome` is a union and the error record is closed, so the compiler warns about a `switch` that misses a case.
  On .NET 10, use `outcome.Error is AddProductError.SkuTaken taken`.

#### Types

| In the document | In the client |
|---|---|
| An object | A `sealed partial record`. A member that is required and never null is `required` in C# |
| An object with a `discriminator` | A base record, and one record for each case |
| An `enum` of texts | An enum |
| An object with properties and an empty `additionalProperties` | A record that has the members without a property in `AdditionalProperties`, and that sends them back |
| `uuid`, `date-time`, `date`, `time`, `uri` | `Guid`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `Uri` |
| `decimal`, `int32`, an integer without a format | `decimal`, `int`, `long` |

A case that the client does not know yet comes back as the base record. A member that the client does not know is ignored,
except when the record has `AdditionalProperties`.

A case without a value for the `discriminator` has no record of its own: it is the base record, which also has the
properties of that case. Such a property can be null, unless every case has it. A case that is a list has its items in
`Values`.

An `anyOf` or `oneOf` without a `discriminator` gets a base record too, when the client can find the cases without it:

- Each choice is a schema with a name that starts with the name of the type, such as `Parcel` and `ParcelLetter`.
- The cases have the same required member, and each case allows only its own value for it.

For any other choice without a `discriminator`, the value is a `JsonElement` with the warning `VSKHTTP003`.

#### Your own code in a client

The clients and the records of the types are `partial`, and the error records are not. A partial class can use the `httpClient` of the generated part:

```csharp
public sealed partial class ProductsClient
{
    public Task<Result> UploadPhotoAsync(Guid id, Stream photo, CancellationToken cancellationToken) =>
        httpClient.PutAsync($"products/{id}/photo", new StreamContent(photo), cancellationToken)
            .ToResultAsync(cancellationToken);
}
```

#### Messages of the generator

The generator reads OpenAPI 3 as JSON, and makes methods for endpoints that send and return JSON.

| Id | Severity | Meaning |
|---|---|---|
| `VSKHTTP001` | Error | The file is not an OpenAPI 3 document in JSON |
| `VSKHTTP002` | Error | An endpoint needs something that the client cannot do, such as a file upload. To leave the endpoint out, add the id to `NoWarn` |
| `VSKHTTP003` | Warning | The document does not say enough about a value. The value is a `JsonElement`, or its record has only a part of the members |
| `VSKHTTP004` | Warning | An endpoint answers with a file, and the document does not know its media type (`*/*`). The method returns a `Result` without the file |

To read a file, write [your own method](#your-own-code-in-a-client) and add `VSKHTTP004` to `NoWarn`. If the document has
the media type of the file, such as `application/pdf`, the endpoint has no method and the message is `VSKHTTP002`.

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

`UnknownSku` comes back with its `Sku`, and a `ValidationError` comes back as a `ValidationError`. The function chooses the
error for every other failure, such as a timeout.

### JSON options

Each method that reads a value or an error record has an overload with `JsonSerializerOptions`. Use it when the API does not
have the default JSON options of ASP.NET Core. The other overloads use `JsonSerializerOptions.Web`.

See [Result Pattern — Reading HTTP Responses](../result-pattern.md#reading-http-responses) for every rule.
