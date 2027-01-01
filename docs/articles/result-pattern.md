# Result Pattern

`Vulthil.Results` provides a railway-oriented `Result` / `Result<T>` type that models success and failure explicitly, eliminating the need to throw exceptions for expected error conditions.

## Core Types

| Type | Description |
|---|---|
| `Result` | Represents success or failure without a value |
| `Result<T>` | Represents success with a value of type `T`, or failure |
| `Error` | Structured error with `Code`, `Description`, `Type` (an `ErrorType`), and an optional `Field` |
| `ValidationError` | An `Error` subtype that carries multiple inner errors |
| `Outcome<TValue, TError>` | Represents success with a value, or one of the errors that `TError` lists (see [Outcome](#outcome-the-errors-in-the-type)) |

## Creating Results

```csharp
// Success
Result ok = Result.Success();
Result<int> typed = Result.Success(42);

// Failure
Error error = Error.NotFound("User.NotFound", "User was not found");
Result<User> failed = Result.Failure<User>(error);

// Validation failure: Field names the input that each inner error is about
var validation = new ValidationError([
    Error.Validation("Email.Required", "Email is required") with { Field = "Email" },
    Error.Validation("Name.TooLong", "Name exceeds 100 characters") with { Field = "Name" }
]);
Result invalidCommand = Result.ValidationFailure(validation);
Result<User> invalid = Result.ValidationFailure<User>(validation);
```

## Error Classifications

`ErrorType` determines how the error maps to HTTP status codes in the API layer:

| ErrorType | Factory Method | HTTP Status | Meaning |
|---|---|---|---|
| `Failure` | `Error.Failure(...)` | 500 Internal Server Error | Unclassified/unexpected failure |
| `NotFound` | `Error.NotFound(...)` | 404 Not Found | The requested resource doesn't exist |
| `Problem` | `Error.Problem(...)` | 400 Bad Request | Client-addressable business-rule violation; full error detail is returned |
| `Conflict` | `Error.Conflict(...)` | 409 Conflict | The request conflicts with current state |
| `Unauthorized` | `Error.Unauthorized(...)` | 401 Unauthorized | The caller is not authenticated (missing or invalid credentials) |
| `Forbidden` | `Error.Forbidden(...)` | 403 Forbidden | The caller is authenticated but not allowed to perform the operation |
| `Validation` | `Error.Validation(...)` / `ValidationError` | 400 Bad Request | Input validation failure; `ValidationError.Errors` carries the per-field details, each inner error naming its `Field` |

`Error.Validation` mints the *inner* errors of a `ValidationError` (this is what `ValidationPipelineBehavior` uses for
FluentValidation failures). `Error.Problem` is for a single, standalone business-rule error — it is a different
classification from `Validation`, not a supertype of it.

## Defining Domain Errors

Keep domain errors as static fields so they are reusable and discoverable:

```csharp
public static class UserErrors
{
    public static readonly Error NotFound =
        Error.NotFound("User.NotFound", "User was not found");

    public static readonly Error EmailTaken =
        Error.Conflict("User.EmailTaken", "Email is already in use");
}
```

## Functional Extensions

The library ships extension methods that let you compose operations without manual `if`/`else` branching. Fourteen
concepts cover the railway; each exists for `Result` and `Result<T>` where it has a meaning, and each has async forms:

| Concept | Purpose | `Result` | `Result<T>` | Async form |
|---|---|---|---|---|
| `Bind` | Chain into an operation that itself returns a result | ✓ | ✓ | `BindAsync` |
| `Map` | Transform the success value (or produce one from a `Result`) | ✓ | ✓ | `MapAsync` |
| `MapError` | Transform the error of a failure | ✓ | ✓ | `MapErrorAsync` |
| `Ensure` | Fail with the given error when a predicate over the value is false | – | ✓ | `EnsureAsync` |
| `Tap` | Run a side effect on success, keep the result | ✓ | ✓ | `TapAsync` |
| `TapError` | Run a side effect on failure, keep the result | ✓ | ✓ | `TapErrorAsync` |
| `Match` | Fold success and failure into one value or action | ✓ | ✓ | `MatchAsync` |
| `Or` | Replace a failure with a ready fallback result | ✓ | ✓ | `OrAsync` |
| `OrElse` | Replace a failure with a result produced from the error | ✓ | ✓ | `OrElseAsync` |
| `Recover` | Replace a failure with a success value produced from the error | – | ✓ | `RecoverAsync` |
| `GetValueOrDefault` | Leave the railway: the value, or a default/fallback on failure | – | ✓ | `GetValueOrDefaultAsync` |
| `ToResult` | Enter the railway: a nullable becomes success or the given error | – | ✓ (from `T?`) | `ToResultAsync` |
| `Zip` | Combine exactly two typed results into a tuple or a projection | – | ✓ | `ZipAsync` |
| `Combine` | Aggregate many results; the typed form collects the values | ✓ | ✓ | `CombineAsync` |

Every async form accepts a `Task<Result>`/`Task<Result<T>>` source, an async lambda, or both, so a chain needs a single
`await` at the end. `Ensure` and `Recover` exist only for `Result<T>`: both are defined over the success value, so they
have no meaning without one.

### Bind – chain dependent operations

```csharp
Result<Order> result = await GetUser(userId)
    .BindAsync(user => CreateOrder(user));
```

If `GetUser` fails, the error propagates and `CreateOrder` is never called.

### Map – transform the success value

```csharp
Result<string> email = getUser
    .Map(user => user.Email);
```

### Tap – execute a side-effect without changing the result

```csharp
Result<User> result = await CreateUser(command)
    .TapAsync(user => logger.LogInformation("Created {Id}", user.Id));
```

### Match – branch on success/failure

```csharp
string message = result.Match(
    onSuccess: user => $"Welcome, {user.Name}",
    onFailure: error => $"Error: {error.Description}");
```

### Ensure – guard the value

```csharp
Result<Order> result = GetOrder(id)
    .Ensure(order => order.Total > 0, OrderErrors.Empty);
```

A failing predicate turns the success into the given error; a failure passes through without evaluating the predicate.

### MapError / TapError – work on the failure side

```csharp
Result<User> result = await FindUser(id)
    .TapErrorAsync(error => logger.LogWarning("Lookup failed: {Code}", error.Code))
    .MapErrorAsync(error => UserErrors.LookupFailed);
```

### Or / OrElse / Recover – fall back

```csharp
Result<Settings> withDefault = LoadUserSettings(id)
    .Or(Result.Success(Settings.Default));            // a ready fallback result

Result<Settings> fromTenant = LoadUserSettings(id)
    .OrElse(error => LoadTenantSettings(tenantId));   // a fallback result computed from the error

Result<Settings> recovered = LoadUserSettings(id)
    .Recover(error => Settings.Default);              // always a success value
```

### GetValueOrDefault / ToResult – leave and enter the railway

```csharp
User? user = await repository.GetByIdAsync(id);
Result<User> found = user.ToResult(UserErrors.NotFound);   // null becomes the given error; `= user` would throw

int count = CountItems(cart).GetValueOrDefault(0);         // the value, or the fallback on failure
```

All extensions have synchronous and asynchronous overloads so they compose naturally with `Task<Result<T>>`.

### Combine / Zip – aggregate multiple results

`Combine` (a sequence of `Result`, or a sequence of `Result<T>` collected into one `Result<IReadOnlyList<T>>`) and
`Zip` (exactly two `Result<T>`) both follow the same aggregation rule:

- **All succeed** → success.
- **Exactly one fails** → that failure's **original error** propagates unwrapped. Combining a single `NotFound`
  failure still surfaces as `NotFound`, not as a validation failure.
- **More than one fails** → the failures are aggregated into a single `ValidationError` whose `Errors` list holds
  every failed error in order.

```csharp
Result combined = ResultExtensions.Combine(CheckName(), CheckEmail(), CheckAge());
// combined.Error is the original NotFound/Conflict/etc. error if only one check failed,
// or a ValidationError aggregating all of them if more than one failed.

Result<(User, Order)> zipped = GetUser(userId).Zip(GetOrder(orderId));
// same rule: a single failure propagates as-is; two failures aggregate into a ValidationError.

Result<IReadOnlyList<Item>> items = ids.Select(LoadItem).Combine();
// typed: success carries every value in source order; failures follow the same rule.
```

`CombineAsync` awaits a sequence (or `params`) of result tasks; `ZipAsync` accepts either side, or both, as a task.

## Outcome: the Errors in the Type

A `Result<T>` can fail with every `Error`, so its type does not say which errors to expect. `Outcome<TValue, TError>`
lists them. It holds one of three cases: the success value, one of the errors of `TError`, or a `ValidationError`.
Use it for an operation whose callers must handle each error; `Result` stays the shorter choice when they do not.

On .NET 11 it is a C# union, declared as `union Outcome<TValue, TError>(TValue, TError, ValidationError)`. On .NET 10 it
is a struct with the same members.

The examples reschedule the delivery of a shipment. The `samples/Shipments` service has a complete endpoint for this
operation.

### Declare the errors

Derive each error from one base record, and give it its `ErrorType` with an attribute:

```csharp
public closed record RescheduleDeliveryError(string Code, string Description) : Error(Code, Description);

[ErrorType(ErrorType.NotFound)]
public sealed record ShipmentNotFound(Guid ShipmentId)
    : RescheduleDeliveryError("Shipment.NotFound", $"Shipment {ShipmentId} was not found.");

[ErrorType(ErrorType.Conflict)]
public sealed record AlreadyDelivered(DateTimeOffset DeliveredAtUtc)
    : RescheduleDeliveryError("Shipment.AlreadyDelivered", "A delivered shipment cannot be rescheduled.");
```

`closed` is a C# 15 keyword: only the same assembly can add an error, so the compiler knows the full list. On .NET 10
write `abstract` instead.

The `Error(code, description)` constructor reads the attribute, so the classification is written once. A derived
record without its own attribute uses the one of its base record. An error record without any `[ErrorType]` throws
`InvalidOperationException` when it is created with that constructor.

### Return an outcome

A value, an error and a `ValidationError` each convert to the outcome. This method belongs to the `Shipment` aggregate:

```csharp
public Outcome<Shipment, RescheduleDeliveryError> RescheduleDelivery(DateTimeOffset estimatedDeliveryUtc)
{
    if (DeliveredAtUtc is { } deliveredAtUtc)
    {
        return new AlreadyDelivered(deliveredAtUtc);
    }

    EstimatedDeliveryUtc = estimatedDeliveryUtc;
    return this;
}
```

Use `Success` as the value type of an operation that returns nothing: `Outcome<Success, CancelShipmentError>`, with
`return new Success();`. A value whose type is an interface converts only on .NET 11; on .NET 10 call the constructor.

### Handle every case

On .NET 11 a `switch` works on the outcome itself. The compiler reports warning `CS8509`
when a case is missing, also for an error that you add later. Turn that warning into an error to stop the build:

```csharp
string message = outcome switch
{
    Shipment shipment => $"Arrives on {shipment.EstimatedDeliveryUtc:d}",
    ShipmentNotFound => "Unknown shipment",
    AlreadyDelivered error => $"Delivered on {error.DeliveredAtUtc:d}",
    ValidationError error => error.Description,
};
```

`Match` works on .NET 10 and .NET 11, with one function for each case. On .NET 10 the compiler cannot check that every
error is handled:

```csharp
string message = outcome.Match(
    onSuccess: shipment => $"Arrives on {shipment.EstimatedDeliveryUtc:d}",
    onError: error => error.Description,
    onValidationError: error => error.Description);
```

`Map` transforms the success value, and `Bind` chains an operation with the same `TError`. Both keep a failure as it
is, and `MapAsync`, `BindAsync` and `MatchAsync` accept a `Task<Outcome<TValue, TError>>`. `IsSuccess`, `IsFailure` and
`Error` work as they do on `Result`; both types implement `IOutcome`.

### A union as the error type

On .NET 11 `TError` can also be a union, which lets several operations share an error record. C# does not convert an
error to the outcome through the union, so it needs a cast:

```csharp
public union CancelShipmentError(ShipmentNotFound, AlreadyPickedUp);

return (CancelShipmentError)new ShipmentNotFound(shipmentId);
```

Every case of the union must derive from `Error`. For any other error case, the `Error` property of the outcome throws
`InvalidOperationException`.

## Ignored Results

A result that nobody reads hides its failure: nothing throws, and the code continues. The package has analyzers that
report this when you build:

```csharp
await orders.SaveAsync(cancellationToken);                 // warning VRES001
var result = await orders.SaveAsync(cancellationToken);    // warning VRES002, when no code reads 'result'

return await orders.SaveAsync(cancellationToken);          // the caller gets the failure
_ = await orders.SaveAsync(cancellationToken);             // ignored on purpose
```

| Id | Severity | Meaning |
|---|---|---|
| `VRES001` | Warning | A statement drops a result. In an editor, a code fix writes `_ =` before the call |
| `VRES002` | Warning | A variable gets a result, and no code reads the variable |
| `VRES003` | Warning | The code reads `Result<T>.Value`, which throws for a failure, and does not check the result |

`VRES001` and `VRES002` are for a `Result`, a `Result<T>`, an `Outcome<TValue, TError>`, every other `IOutcome`, and a
task of one, awaited or not. They do not report a result when other code already got the failure:

- `TapError` and `Recover` give the error to your function. A `Tap` after them changes nothing.
- Your own extension method that takes a result and returns the same type, for example a method that logs the error.
- A check that returns the value it checked, such as `Assert.IsType<Result>(result)`.

`VRES003` reports a value only when the code got the result from a call and uses it for nothing else:

```csharp
Result<Order> found = await FindOrderAsync(id);
Console.WriteLine(found.Value.Description);    // warning VRES003

Result<Order> other = await FindOrderAsync(otherId);
Console.WriteLine(other.Match(                 // handles both cases
    order => order.Description,
    error => error.Description));
```

In a test, `result.Value` without a check is fine: a failure throws, and the test fails. Turn `VRES003` off for your
test projects.

The rules do not follow a result through the code. They do not see a variable that gets a second result before the first
one is read, the results of a `Task.WhenAll`, or a lambda that returns the task of a result as a plain `Task`.

Each project that uses the package gets the rules, also when the package comes through another package or project. With
`TreatWarningsAsErrors`, they stop the build. To turn a rule off for some files, add it to `.editorconfig`:

```ini
[tests/**.cs]
dotnet_diagnostic.VRES003.severity = none
```

## Sharp Edges

A few behaviors are easy to trip over. They are intentional for now; genuinely breaking fixes (marked below) are
deferred to a future major version.

- **A `default` outcome holds no case.** `Outcome<TValue, TError>` is a struct, so `default` compiles. Such an outcome
  counts as a failure, so a transaction rolls back, but its `Error` and `Match` throw `InvalidOperationException`.
- **An outcome has no JSON form.** `System.Text.Json` throws `NotSupportedException` when it writes or reads an
  `Outcome<TValue, TError>`. An endpoint that returns the outcome without `ToIResult()` therefore answers with a `500`,
  and not with a `200` that has the error as its body. To store or send an outcome, choose what to write with `Match`,
  or add your own converter for it to `JsonSerializerOptions.Converters`.
- **The implicit `TValue → Result<TValue>` conversion throws on `null`.** Assigning a `null` value to a
  `Result<TValue>` throws `ArgumentNullException` instead of producing a failure, because a failure picked by an
  assignment is easy to miss. For a value that may be `null`, call `ToResult(error)` with the error that fits.
- **`Result` and `Result<T>` have no value equality.** Both are plain classes with no `Equals`/`GetHashCode`
  override, so two results are only equal by reference — two separately-constructed successes (or two
  identically-failed results) are never `Equals`-equal. Compare `IsSuccess`/`Error`/`Value` instead of the result
  itself. *(Adding value equality is a tracked future breaking change.)*
- **A custom error that "looks like" `Error.None` is a valid failure error.** The `Result` constructor rejects a
  failure whose error is literally the `Error.None` singleton, but a custom error with the same empty code and
  description (e.g. `Error.Failure(string.Empty, string.Empty)`) is a distinct object and is accepted — it is not
  treated as "no error" just because its field values match.

## Mapping to HTTP Responses

`Vulthil.SharedKernel.Api` provides helpers that turn a `Result` into the correct HTTP response with typed results for OpenAPI documentation:

```csharp
// Minimal API endpoint – returns Results<Ok<UserDto>, ProblemHttpResult>; the errors it can produce are declared once
app.MapGet("/users/{id:guid}", async (Guid id, ISender sender) =>
{
    var result = await sender.SendAsync(new GetUserQuery(id));
    return result.ToIResult();
})
.ProducesErrors(ErrorType.NotFound);

// Controller-based endpoint with typed results
[ProducesError(ErrorType.NotFound)]
public async Task<Results<Ok<UserDto>, ProblemHttpResult>> Get(Guid id)
{
    var result = await _sender.SendAsync(new GetUserQuery(id));
    return result.ToIResult();
}

// Controller-based endpoint with IActionResult
public async Task<IActionResult> Get(Guid id)
{
    var result = await _sender.SendAsync(new GetUserQuery(id));
    return result.ToActionResult(this);
}
```

Success maps to `200 Ok<T>` (`Result<T>`), `204 NoContent` (non-generic `Result`), or `201 CreatedAtRoute<T>`
via `ToCreatedAtRouteHttpResult`. Every failure returns one `ProblemHttpResult`: an RFC 7807 problem body with the
status from the [table above](#error-classifications) and the error's `Description` as `detail`. Every problem body
for an error has the same two maps: `errors` lists the error messages by their `Field`, and `errorCodes` lists their
codes under the same keys, in the same order. An error without a `Field` is listed under the empty key `""`, so a
client can always read the codes from `errorCodes`.

- For a `Validation` error the body is the standard ASP.NET Core `HttpValidationProblemDetails`, with one entry for
  each inner error.
- For every other error type the body is a `ProblemDetails` with the one error in both maps. It also has a member
  named after the error's `Code` that holds the description in a one-element array. Only this member tells a `Problem`
  error from a `Validation` error, because both have the status `400`.

A failed result, a bare `error.ToIResult()` and a controller's `ToActionResult(this)` all send the same response for
the same error: one builder creates the body, and the problem-details service completes it with `type`, `title`,
`instance` and the trace identifiers.

A validation problem for a missing email and a name that is too short:

```json
{
  "title": "One or more validation errors occurred.",
  "status": 400,
  "detail": "One or more validation errors occurred",
  "errors": {
    "Email": ["Email is required"],
    "Name": ["Name is required", "Name is too short"]
  },
  "errorCodes": {
    "Email": ["Email.Required"],
    "Name": ["Name.Required", "Name.TooShort"]
  }
}
```

A not-found problem for an unknown user:

```json
{
  "title": "Not Found",
  "status": 404,
  "detail": "User was not found",
  "errors": {
    "": ["User was not found"]
  },
  "errorCodes": {
    "": ["User.NotFound"]
  },
  "User.NotFound": ["User was not found"]
}
```

### Send the properties of an error

An error record can have properties of its own, such as `DeliveredAtUtc` on `AlreadyDelivered`. A problem response leaves
them out, because an error can hold data that a client must not see. Add `[PublicError]` to a record to send them:

```csharp
[PublicError]
[ErrorType(ErrorType.Conflict)]
public sealed record AlreadyDelivered(DateTimeOffset DeliveredAtUtc)
    : RescheduleDeliveryError("Shipment.AlreadyDelivered", "A delivered shipment cannot be rescheduled.");
```

The problem response then also has an `errorData` member, with the name of the record as `$type`:

```json
"errorData": {
  "$type": "AlreadyDelivered",
  "deliveredAtUtc": "2026-05-04T09:30:00+00:00"
}
```

- `errorData` has the properties of the record, but not the ones that every `Error` has. Those are in the other members.
- On a base record, the attribute counts for every record that derives from it.
- For an endpoint that returns `ToIResult()` or `ToCreatedAtRouteHttpResult(...)` of an `Outcome`, OpenAPI documents the
  `errorData` of each public record under the status code of its error type.
- The name of the record is part of the contract. A client that does not know the name still gets the code and the
  description.
- Two public records of one error type cannot have the same name. ASP.NET Core then throws `InvalidOperationException`
  when it builds the endpoint.
- Give the public records of different error types different names too. A generated client finds a record by its name.

### Exceptions that carry an error

`AddProblemDetailsHandling()` registers an exception handler for exceptions nothing else caught, and
`UseProblemDetailsHandling()` adds the middleware that runs it. Call `UseProblemDetailsHandling()` first, so it wraps
the whole request pipeline:

```csharp
builder.Services.AddProblemDetailsHandling();

var app = builder.Build();
app.UseProblemDetailsHandling();
```

Without the middleware, the handler never runs. `UseProblemDetailsHandling()` also adds the status-code pages, so an
empty error response (for example a `404` for an unknown route, or the
[`401` and `403`](packages/vulthil-sharedkernel-api.md#401-and-403-answers) of the authorization) gets a problem body too. An exception that
implements `IHasError` is answered with the same problem response as a failed result with its error:

- A `DomainException` carries the `Error` it was created with, so
  `DomainException(Error.Conflict("User.AlreadyInactive", …))` gives `409 Conflict`.
- The validation pipeline throws a `CommandValidationException` for a command that returns neither a `Result` nor an
  `Outcome`; it carries the `ValidationError`, so the client gets the same `400` validation problem as a failed result.
- An exception of your own can implement `IHasError` to be answered the same way.

A `BadHttpRequestException` is answered with its own `StatusCode`. ASP.NET Core throws it for a request it cannot read:
`400` for malformed JSON or a missing parameter, `413` for a body that is too large, `415` for a body that is not JSON. By
default, a minimal API throws it for a request it cannot bind only in Development (`RouteHandlerOptions.ThrowOnBadRequest`)
and otherwise only sets the status code, so the client gets the same status code in every environment.

Every other exception is answered with a generic `500`. The body of a `BadHttpRequestException` or a generic `500` never
includes the exception message; the log has it. The handler logs a client error (`4xx`) at `Warning` and a server error
at `Error`.

The exception handler middleware of ASP.NET Core can add its own `Error` line for an unhandled exception. It adds none for
a client error, also when the client does not accept JSON, or when an error page of your own answers the request with a
status code below `500`. To decide yourself, set `SuppressDiagnosticsCallback`. Your callback replaces this rule. It also
controls the `Microsoft.AspNetCore.Diagnostics.HandledException` diagnostic event and the `error.type` tag that the
middleware adds to the `http.server.request.duration` metric:

```csharp
builder.Services.Configure<ExceptionHandlerOptions>(options =>
    options.SuppressDiagnosticsCallback = context =>
        context.ExceptionHandledBy == ExceptionHandledType.ExceptionHandlerService); // The default of ASP.NET Core.
```

### Documenting the errors an endpoint can produce

An [`Outcome`](#outcome-the-errors-in-the-type) names its errors in its type, so it documents them itself (see
[below](#an-outcome-documents-itself)). The type of a `Result` does not say which errors the handler behind the endpoint
can return. Its typed unions therefore contain only what is always true — the success member and `ProblemHttpResult` —
and the endpoint declares its errors once, in error terms, never as status codes:

- Minimal APIs: `.ProducesErrors(ErrorType.NotFound, ErrorType.Conflict)` on the route or route group.
- Controllers (or a minimal API lambda): `[ProducesError(ErrorType.NotFound)]`, one attribute per error type.

Both emit standard response metadata (`ProducesErrorAttribute` is a `ProducesResponseTypeAttribute`), so OpenAPI
documents the declared problem responses — with the status and body schema taken from the same mapping the
runtime uses — plus a `500` on every operation, because an unclassified `Failure` is always possible. An endpoint
that declares nothing documents its success response and `500`. An endpoint with authorization also documents the
[`401` and `403`](packages/vulthil-sharedkernel-api.md#401-and-403-answers) of that authorization.

### An outcome documents itself

`ToIResult()` and `ToCreatedAtRouteHttpResult(...)` on an `Outcome` return `ProblemHttpResult<TError>` as the failure
member. OpenAPI gets one problem response for each status code that the errors of `TError` map to, so the endpoint
declares nothing:

```csharp
// Documents 200, 400, 404, 409 and 500
app.MapPut("/shipments/{id:guid}/estimated-delivery", async (Guid id, RescheduleRequest request, ISender sender) =>
    (await sender.SendAsync(new RescheduleDeliveryCommand(id, request.EstimatedDeliveryUtc))).ToIResult());

// The same for a controller action that returns the typed result
[HttpPut("{id:guid}/estimated-delivery")]
public async Task<Results<Ok<ShipmentDto>, ProblemHttpResult<RescheduleDeliveryError>>> Reschedule(Guid id, RescheduleRequest request) =>
    (await _sender.SendAsync(new RescheduleDeliveryCommand(id, request.EstimatedDeliveryUtc))).ToIResult();
```

- Return `ToIResult()`, not the outcome itself: an outcome has no JSON form, so such an endpoint answers with a `500`.
- An `Outcome<Success, TError>` is answered with `204 No Content`.
- A `400` is always documented, because every outcome can carry a `ValidationError`. It has the validation problem as
  its schema, also when an `ErrorType.Problem` error shares the status.
- Every error record needs an `[ErrorType]`. An endpoint with a record that has none throws
  `InvalidOperationException` when ASP.NET Core builds the endpoints, and the message names the record.
- With `Error` itself as `TError`, or with `ToActionResult(this)`, the errors are not in the type of the response, so
  declare them with `ProducesErrors(...)` or `[ProducesError(...)]`.

## Reading HTTP Responses

`Vulthil.SharedKernel.Http` is the other direction: it turns the answer of such an API back into a `Result` or an
`Outcome`. It works with a plain `HttpClient` and does not need ASP.NET Core. Call the method directly on the request:

```csharp
public sealed class ShipmentsClient(HttpClient httpClient)
{
    public Task<Result<ShipmentDto>> GetAsync(Guid id, CancellationToken cancellationToken) =>
        httpClient.GetAsync($"shipments/{id}", cancellationToken)
            .ToResultAsync<ShipmentDto>(cancellationToken);

    public Task<Result> CancelAsync(Guid id, CancellationToken cancellationToken) =>
        httpClient.DeleteAsync($"shipments/{id}", cancellationToken)
            .ToResultAsync(cancellationToken);
}
```

The error of a failed result is the error that the service answered with: the same `Code`, `Description`, `Field` and
`Type`, and a `ValidationError` with each inner error.

### Read an outcome

`ToOutcomeAsync` gives each public error back as its own record. In this example, `RescheduleFailed` is one more record of
`RescheduleDeliveryError`:

```csharp
public Task<Outcome<Success, RescheduleDeliveryError>> RescheduleAsync(Guid id, RescheduleRequest request, CancellationToken cancellationToken) =>
    httpClient.PutAsJsonAsync($"shipments/{id}/estimated-delivery", request, cancellationToken)
        .ToOutcomeAsync<RescheduleDeliveryError>(error => new RescheduleFailed(error.Description), cancellationToken);
```

- A record needs `[PublicError]` on both sides. The service and the client can share the record in one assembly, or the
  client can declare a record with the same name and the same properties.
- The constructor of the record in the client sets the code and the description, so a client with its own record can have
  its own text.
- A `ValidationError` comes back as a `ValidationError`.
- The function gets every other failure, and chooses the error for it. This is a service that does not answer, an error
  record without `[PublicError]`, or a record that the error type does not list.

On .NET 11, a client that handles only some errors by itself can use a union with `Error`. The function then keeps every
other error as it is:

```csharp
public union AddProductError(SkuTaken, Error);

httpClient.PostAsJsonAsync("products", request, cancellationToken)
    .ToOutcomeAsync<CreatedId, AddProductError>(error => error, cancellationToken);
```

### When there is no usable answer

A call without a usable answer is a failed result too, with one of these codes. The first four have the type `Failure`:

| Code | When |
|---|---|
| `Http.Unavailable` | The service cannot be reached, the connection breaks, or a circuit breaker is open |
| `Http.Timeout` | The service does not answer in time |
| `Http.EmptyBody` | The answer is a success without a body, and the caller expects a value |
| `Http.InvalidBody` | The answer is a success, and its body is not the JSON of the value |
| `Http.` and the status code, such as `Http.502` | The answer is a failure without an error code, for example from a proxy. The type fits the status code |

The descriptions of the first four never contain the address of the service or the text of an exception, so they are safe
to show. `HttpErrors` has their codes as constants.

- A timeout or an open circuit of the .NET resilience handler (`AddStandardResilienceHandler`) counts as well.
- A call that the caller cancels throws `OperationCanceledException`. Any other exception, for example for a request
  without a base address, is a mistake in the calling code and is not caught.
- A `400` with a Validation error and a `400` with a Problem error come back with their own types. A `422` comes back as a
  Problem error.
- A validation problem that ASP.NET Core creates by itself has no codes, so each inner error has the code `Http.400`.

### Use it with other clients

The package can [generate the clients](packages/vulthil-sharedkernel-http.md#generate-clients-from-an-openapi-document) from
an OpenAPI document. Any other client that gives you a `Task<HttpResponseMessage>` works directly, for example
a Refit interface method with that return type. For a client that throws an exception with the status code and the body,
read the error from those two:

```csharp
Error error = HttpErrors.FromResponse(statusCode, body);
```

The body is the text of the answer. Without it, the error has only the code of the status, such as `Http.404`.

To give other teams a typed client, put the generated clients in a package. You can also write a class such as
`ShipmentsClient` by hand, and share its contracts and the error records with the service.
