# Vulthil.SharedKernel.Api

Use `Vulthil.SharedKernel.Api` to standardize API endpoint composition.

## When to use

- Endpoint/controller base abstractions
- API-layer extension methods and conventions
- Rolling deploys without failed requests (graceful shutdown)

## Pattern

- Keep transport concerns in API layer
- Translate `Result` and `Outcome` values to HTTP responses centrally
- Reuse endpoint conventions across services

## Usage

### Minimal API endpoints

```csharp
public sealed class GetUserEndpoint : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapGet("/users/{id:guid}", async (Guid id, ISender sender) =>
        {
            var result = await sender.SendAsync(new GetUserQuery(id));
            return result.ToIResult();
        })
        .ProducesErrors(ErrorType.NotFound);
    }
}
```

`ToIResult()` returns `Results<Ok<T>, ProblemHttpResult>`: the success member documents itself, and every failure is
returned as one problem response (RFC 7807) with the status mapped from the `ErrorType` and the error's description
as `detail`. Every problem lists the error messages by field in `errors` and their codes under the same keys in
`errorCodes`; a validation failure is the standard validation problem, with one entry for each inner error. Declare the errors an endpoint can produce with `ProducesErrors(...)` (or `[ProducesError(...)]`), in
error terms, and OpenAPI documents those problem responses. It also has a `500` on every operation, and the
[`401` and `403`](#401-and-403-answers) of the authorization. See
[Result Pattern — Mapping to HTTP Responses](../result-pattern.md#mapping-to-http-responses).

An `Outcome<TValue, TError>` lists its errors in its type, so its `ToIResult()` documents them without `ProducesErrors(...)`.
See [Result Pattern — An outcome documents itself](../result-pattern.md#an-outcome-documents-itself).

A client gets the code and the description of an error, but not the other properties of its record. Add `[PublicError]`
to a record to send them too, and to document them in OpenAPI. See
[Result Pattern — Send the properties of an error](../result-pattern.md#send-the-properties-of-an-error).

### Registration and mapping

```csharp
// In Program.cs
builder.Services.AddProblemDetailsHandling();
builder.Services.AddEndpoints(typeof(Program).Assembly);
builder.Services.AddOpenApiServices();

var app = builder.Build();

app.UseProblemDetailsHandling();
app.MapEndpoints();
app.MapOpenApiEndpoints();
```

`AddProblemDetailsHandling()` registers the problem-details service and the exception handler, and
`UseProblemDetailsHandling()` adds the middleware that runs them. Call it first, so it wraps the whole pipeline.
See [Result Pattern — Exceptions that carry an error](../result-pattern.md#exceptions-that-carry-an-error), and
[401 and 403 answers](#401-and-403-answers) for the requests that authorization refuses.

`MapEndpoints` maps to any `IEndpointRouteBuilder` and returns it, so a route group maps the endpoints under its
prefix:

```csharp
app.MapGroup("api").WithTags("Orders").MapEndpoints();
```

### Schema names in the OpenAPI document

An OpenAPI document finds the schema of a type by its name. ASP.NET Core uses the short name of the type and keeps only
the first schema with a name, so two endpoints that each have a nested `Request` record would both be described by the
first one. `AddOpenApiServices` gives each type its own name:

| Type | Name |
|---|---|
| A type that is not nested, such as `OrderDto` or `Page<OrderDto>` | The ASP.NET Core name: `OrderDto`, `PageOfOrderDto` |
| A nested type, such as `PlaceOrder.Request` | The names of the types around it come first: `PlaceOrderRequest` |
| A generic type with a nested type in it, such as `Page<PlaceOrder.Response>` | `PageOfPlaceOrderResponse` |
| A case that is nested in its `[JsonPolymorphic]` type, such as `DeliveryStatus.Failed` | ASP.NET Core puts the name of that type first: `DeliveryStatusFailed` |
| A type or a case whose name another type already has, for example from another namespace | A number at the end: `Address`, `Address2` |

- **The numbers follow the order of the endpoints.** A new endpoint can move a number to another type. Give the types
  different names when a client is generated from the document.
- **The names of nested types are not the short names of version 2.3.0 and earlier.** `Request` is now
  `PlaceOrderRequest`, so a client that is generated again gets new type names. The `500` answer of every operation is
  now the shared `ProblemDetails` schema, and not a copy for each operation. The JSON of the requests and responses is
  the same.
- **Use your own names** with `CreateSchemaReferenceId`. Your function must give each type a different name, because the
  document describes two types with one name by the first one:

```csharp
builder.Services.AddOpenApiServices("v1", options =>
    options.CreateSchemaReferenceId = typeInfo =>
        OpenApiOptions.CreateDefaultSchemaReferenceId(typeInfo) is null
            ? null // The document writes the schema inline.
            : MySchemaNames.For(typeInfo.Type));
```

### Types that a client generator can read

A client generator chooses the type of a value by its schema. ASP.NET Core leaves some facts out, and a client from NSwag
then has the wrong types or cannot read an answer. `AddOpenApiServices` adds them:

| Type | Schema |
|---|---|
| An enum that is sent as text (`JsonStringEnumConverter`) | `type: string` next to its values |
| A `decimal` | `format: decimal`, and not `double`, so money stays exact |
| A `[JsonPolymorphic]` type with a discriminator | A base schema with the discriminator, which is a text, a number or both, the same as in the JSON. The schema of each case inherits from it with `allOf` |
| A case that is a list or a dictionary, such as `class Fees : List<Money>, IStock` | A schema with a name, the same as for any other case. The items of the list are in `$values` |
| A type with `[JsonExtensionData]`, or a case that is a dictionary with values of any type, such as `class Bag : Dictionary<string, object>, IStock` | An empty `additionalProperties`, because the JSON can have other members with any value. A generated client then keeps them |
| A type that comes a second time, such as the second `List<List<int>>` of a type, or a class inside a class that comes again | Its complete schema. ASP.NET Core can write an empty schema for it |
| An item of a list or a value of a dictionary that can be null, such as in `List<Money?>` | A choice between `null` and the schema of the struct or enum, the same as for a property of that type |
| A property with a default value, or a property with `[Obsolete]` | The fact at the property, and not in the schema of its type, because other properties use that schema too |
| A file, such as `TypedResults.File`, a `FileResult` of a controller, or `.Produces<FileContentHttpResult>()` | Binary content with the media type `*/*`, because only the running endpoint knows the media type of its file |

- **A type with cases is a base type in the client.** The client can check the case with `is`, as in the service. A
  generator that makes a union from `anyOf` gets a base type here too.
- **Some types with cases stay `anyOf`:** a type whose cases are sent without the discriminator, a type with a case that
  is a dictionary with values of one type, and a type whose cases allow no other JSON properties
  (`JsonUnmappedMemberHandling.Disallow`).
- **Two kinds of types stay `anyOf` and have no `discriminator`.** The schema of each case has its own value, and the
  [generated client](vulthil-sharedkernel-http.md#types) reads the cases with it:
  - A base type that is not abstract and is not one of its own cases, such as
    `[JsonDerivedType(typeof(Letter), "letter")] record Parcel(decimal Weight)`. A `Parcel` is sent without a value, and a
    client from NSwag cannot read such a `Parcel` when the document has a `discriminator`.
  - A type with a number and a text that look the same, such as `1` and `"1"`. The `discriminator` has one place for both.
- **The schema of `ProblemDetails` does not show its `Extensions`**, because a client ignores the members of a problem that
  it does not know.
- **A nullable struct** such as `Money?` has the same schema as the struct, with the facts of this table in its members.
- **A type in a C# union** has the same schema as in any other answer, with the facts of this table in its members.
- **A C# union with a case that can be null**, such as `union Payment(Money?, Refusal)`, can be `null` in the JSON, so its
  schema allows `null`. The schema of `Money` does not.
- **A property without a setter** can be null when its type can, such as `Money? Total { get; }`.
- **The document does not show null items of a reference type**, such as in `List<Item?>`. The JSON facts of the list do not
  have that information.
- **The document knows a file from the return type of the endpoint, or from a file type that the endpoint names.**
  `Results.File` returns `IResult`, so use `TypedResults.File`, or add `.Produces<FileContentHttpResult>()`. When you know
  the media type, describe it with `.Produces<Stream>(200, "application/pdf")`, and the document has that media type.
- **A client of version 2.3.0 or earlier gets other types** when it is generated again: a `double` becomes a `decimal`, and
  the cases get a base type. A client of version 2.4.2 or earlier gets the same `decimal` in a nullable struct and in a C#
  union, binary content for a file, and items that can be null (`Money?` in place of `Money`). A property of a public error
  record that can be null gets a nullable type too, and an enum that is never null gets a type without null (`Color` in
  place of `Color?`). A class that had an empty schema gets its own type in place of `JsonElement`. A type inside a
  public error record has its own name, as in any other answer (`Money`), and is not a copy with a name from the record
  (`RefundRefusedAmount`). The JSON of the requests and responses is the same.

### 401 and 403 answers

ASP.NET Core answers a request without a login with `401`, and a request of a user without rights with `403`. Both answers
have no body of their own. With `AddProblemDetailsHandling()` and `UseProblemDetailsHandling()` they have a complete problem
body:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.2",
  "title": "Unauthorized",
  "status": 401,
  "instance": "GET /orders",
  "requestId": "0HNR803REMK41:00000001",
  "traceId": "00-b99bb0fe4a009243737adf57cae819bf-5a0b0a6ad9ae77a3-00"
}
```

- **The place of `UseAuthorization()` does not matter.** `WebApplication` runs the authorization in front of your own
  middleware when you do not call `UseAuthorization()`. Those answers have the body too, and so has the `500` of an exception
  in an authorization handler. This does not work when you call `UseProblemDetailsHandling()` in a branch, such as in
  `UseWhen(...)`.
- **The rest of the answer stays the same:** the `WWW-Authenticate` header, a body that the authentication scheme writes
  itself, the redirect of a cookie login, and an `IAuthorizationMiddlewareResultHandler` of the application.
- **A client that does not accept JSON** gets the status code as plain text.
- **An endpoint with `[SkipStatusCodePages]`** keeps an empty answer.

`AddOpenApiServices` describes both answers, with the `ProblemDetails` schema as `application/problem+json`:

| Operation | Answers |
|---|---|
| Needs a login, such as `[Authorize]` | `401` |
| Needs more than a login, such as a role, a claim or a requirement of your own | `401` and `403` |
| Open for everyone | None of them |

- **An answer that the operation describes itself stays**, for example with `ProducesErrors(...)`, `.ProducesProblem(403)` or
  `[ProducesResponseType<MyError>(401)]`. An answer without a body gets the `ProblemDetails` body.
- **The document does not know a check that is not authorization**, such as your own middleware, an endpoint filter or an
  MVC authorization filter that answers `401`. Declare that answer by hand:

  ```csharp
  app.MapGet("/orders", GetOrders)
      .AddEndpointFilter<ApiKeyFilter>()
      .ProducesErrors(ErrorType.Unauthorized);
  ```

  A controller or an action uses `[ProducesError(ErrorType.Unauthorized)]`.
- **A cookie login sends a browser page to its login page** with `302`. An endpoint that returns plain text or HTML is such a
  page, and the document still shows `401` for it.
- **A policy that lets everyone in**, such as `RequireAssertion(_ => true)`, gives the operation both answers, because only a
  request can tell the result of a policy.
- **A policy that does not exist, or a policy provider that fails**, does not stop the document. The operation has both
  answers, and a warning in the log tells the reason.
- **An action of a controller can have several routes**, when the application calls `MapControllers()` in more than one route
  group. The document has one operation for the action, and that is the route without a prefix. When each route has a prefix,
  the operation has the answers of its strictest route.

### Show the login in the OpenAPI document

ASP.NET Core does not tell in the document which login an API uses. Describe the login with `AddSecurityScheme`:

```csharp
builder.Services.AddOpenApiServices("v1", options =>
    options.AddSecurityScheme("bearer", _ => new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
    }));
```

The document then has the login with the name `bearer`, and each operation that needs a login refers to it. The method only
describes the login, so register the authentication and the authorization of the application as usual.

The function gets the services of the application, for example to read the address of a login server:

```csharp
options.AddSecurityScheme("oidc", services => new OpenApiSecurityScheme
{
    Type = SecuritySchemeType.OpenIdConnect,
    OpenIdConnectUrl = new Uri($"{services.GetRequiredService<IOptions<LoginOptions>>().Value.Authority}/.well-known/openid-configuration"),
});
```

The document follows the rules that ASP.NET Core uses for a request:

| Operation | Has the login |
|---|---|
| `[Authorize]` on the endpoint, the controller or the action | Yes |
| `RequireAuthorization(...)` on the endpoint, its route group or `MapControllers()` | Yes |
| An attribute that implements `IAuthorizationRequirementData` | Yes |
| An `AuthorizeFilter` in the filters of MVC | Yes |
| No authorization of its own, and the application has a `FallbackPolicy` | Yes. The document asks the `IAuthorizationPolicyProvider` of the application, so your own provider works too |
| `[AllowAnonymous]` or `AllowAnonymous()`, also next to one of the above | No |

The [`401` and `403` answers](#401-and-403-answers) of these operations are in the document with and without
`AddSecurityScheme`, and the limits of that section count for the login too.

- **More than one login:** call the method for each one. Give each login the name of its authentication scheme, such as
  `Bearer` or `Cookies` (upper and lower case do not matter). The document then shows which logins an operation accepts:
  - `[Authorize(AuthenticationSchemes = "...")]`, or a policy with schemes: only the logins of those schemes.
  - No schemes: the login of the default scheme, and not the logins of the other schemes.
  - No login has the name of an accepted scheme: every login, because the document cannot know which one is right.
- **The document needs a login too when the application has a `FallbackPolicy`.** Open it with
  `app.MapOpenApiEndpoints().AllowAnonymous()`.

A build that [writes the document](#write-the-openapi-document-in-a-build) runs the function too. When the function fails,
for example because the build does not have a setting, the build stops with that error. A document without the login would be
wrong. Give the function an address for the build:

```csharp
options.AddSecurityScheme("oidc", services =>
{
    var authority = OpenApiDocumentBuild.IsRunning
        ? "https://login.example.com"
        : services.GetRequiredService<IOptions<LoginOptions>>().Value.Authority;

    return new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.OpenIdConnect,
        OpenIdConnectUrl = new Uri($"{authority}/.well-known/openid-configuration"),
    };
});
```

### Write the OpenAPI document in a build

A client generator needs the document as a file. Set one property in the project file of the service, and each build writes
the document:

```xml
<PropertyGroup>
  <OpenApiGenerateDocuments>true</OpenApiGenerateDocuments>
</PropertyGroup>
```

The file is `obj/<project name>.json`. A document that `AddOpenApiServices` gives another name than `v1` is in
`obj/<project name>_<document name>.json`, with the document name in lower case. Set `OpenApiDocumentsDirectory` to write it to another folder.

The Microsoft package `Microsoft.Extensions.ApiDescription.Server` does the work. It comes with `Vulthil.SharedKernel.Api`,
which turns it off in every project that does not set the property, also when the project references the Microsoft package
itself. The service needs its own `PackageReference` to `Vulthil.SharedKernel.Api`: if it gets the package only through
another project, the build stops with an error that says so.

The build starts your application to read the document. A build has no message broker, no database, and no connection
strings, so the Vulthil packages do not connect in that run. You add no code for this, and a normal run of the application
does not change:

- **Hosted services:** `AddOpenApiServices` starts only the web server. The outbox relay, the consumers, the retention
  sweeps, and every other hosted service stay off, also the ones that you register yourself.
- **Options:** `ValidateOnStart` does not check the options, because a build does not have the settings of the application.
- **Database:** `MigrateAsync` and `EnsureCreatedAsync` do nothing. `UseMySql` and `UseCosmos` accept a missing connection
  string.

- **Logins:** the function of [`AddSecurityScheme`](#show-the-login-in-the-openapi-document) runs, so it needs a value for each
  setting that the build does not have.

The rest of `Program.cs` runs as usual. If it connects to another system before `app.RunAsync()`, or reads options that a
build does not have, skip that part in the build:

```csharp
if (!OpenApiDocumentBuild.IsRunning)
{
    await LoadSettingsFromAnotherServiceAsync();
}
```

Register all services as usual, also the ones that need such a system. A parameter of an endpoint whose type is not
registered counts as the request body.

### Make a client from the document

[Vulthil.SharedKernel.Http](vulthil-sharedkernel-http.md#generate-clients-from-an-openapi-document) generates typed clients
from the document. Each method returns a `Result` or an `Outcome`, with the errors of the service.

For other generators, such as NSwag, Kiota or Refitter, give the same file to them. Their methods usually throw an exception
for an answer that failed.

### Controller-based endpoints

Derive from `BaseController` for the standard `[ApiController]`/route conventions and a `Logger` property resolved for the concrete controller type (no constructor logger argument required). Controllers can return typed results directly for OpenAPI documentation:

```csharp
public sealed class UsersController(ISender sender) : BaseController
{
    [HttpGet("{id:guid}")]
    [ProducesError(ErrorType.NotFound)]
    public async Task<Results<Ok<UserDto>, ProblemHttpResult>> Get(Guid id)
    {
        var result = await sender.SendAsync(new GetUserQuery(id));
        return result.ToIResult();
    }
}
```

Or use `IActionResult`: `ToActionResult(this)` sends the same problem response as the minimal-API path, and
`[ProducesError]` documents the problem responses here too:

```csharp
public sealed class UsersController(ISender sender) : BaseController
{
    [HttpGet("{id:guid}")]
    [ProducesError(ErrorType.NotFound)]
    public async Task<IActionResult> Get(Guid id)
    {
        var result = await sender.SendAsync(new GetUserQuery(id));
        return result.ToActionResult(this);
    }
}
```

`ToActionResultAsync(this)` does the same directly on the task that `SendAsync` returns.

### Graceful shutdown

When a platform stops an instance, for example in a rolling deploy, the router in front of it learns this a few
seconds later. In that time a request can still reach the instance after its web server has closed. Add the graceful
shutdown to close that gap:

```csharp
builder.Services.AddGracefulShutdown();
```

When the host starts to stop:

1. The readiness health check `graceful-shutdown` (tag `ready`) fails, so a router that polls the readiness endpoint
   stops sending traffic.
2. The application keeps serving for `GracefulShutdown:Delay`. The web server still answers, and the message
   consumers keep running.
3. The host stops its services: the web server finishes its requests, and the consumers finish their messages.

| Setting | Default |
|---|---|
| `GracefulShutdown:Delay` | 10 seconds when the application runs in Kubernetes (the `KUBERNETES_SERVICE_HOST` variable is set), otherwise 0. |

Set the delay in configuration, or in code with `AddGracefulShutdown(options => options.Delay = ...)`; the code
wins.

- **Map the check to readiness only.** A stopping application is not ready, but it is alive, so the check must not be
  part of the liveness endpoint. The Aspire service defaults map `/health` to every check, so it includes this one.
- **Kubernetes** takes a stopping pod out of its Services by itself, so there the wait matters and the check does no
  harm. Behind a load balancer that polls the readiness endpoint, set the delay to at least the poll interval
  times the number of failed polls after which it removes the instance.
- **The wait is part of `HostOptions.ShutdownTimeout`** (30 seconds by default). With a 10-second wait, the services
  get the other 20 seconds to stop. In Kubernetes, set `terminationGracePeriodSeconds` longer than the shutdown
  timeout.
- **Only a stop from the platform waits:** a signal such as `SIGTERM`, a service stop, or
  `IHostApplicationLifetime.StopApplication`. Code that calls `IHost.StopAsync` directly, as a test host does when it
  is disposed, stops at once, so tests do not wait.
- **A Kubernetes `preStop` sleep** gives the same wait without code, outside the shutdown timeout. Do not use both,
  or the waits add up.
