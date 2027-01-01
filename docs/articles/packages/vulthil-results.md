# Vulthil.Results

Use `Vulthil.Results` to model success/failure explicitly without exceptions.

## When to use

- Returning validation/business errors without exceptions
- Chaining operations with predictable control flow

## Pattern

- Return `Result`/`Result<T>` from application logic, or `Outcome<TValue, TError>` when callers must handle each error
- Map infrastructure/domain failures to `Error` values
- Keep controllers/endpoints responsible for HTTP mapping

## Usage

### Creating results

```csharp
// Success
Result result = Result.Success();
Result<int> typed = Result.Success(42);

// Failure
Error error = Error.NotFound("User.NotFound", "User was not found");
Result<User> failed = Result.Failure<User>(error);

// Validation failure, with or without a value type
var validation = new ValidationError([Error.Validation("Email.Required", "Email is required")]);
Result invalid = Result.ValidationFailure(validation);
Result<User> invalidUser = Result.ValidationFailure<User>(validation);
```

### Defining domain errors

```csharp
public static class UserErrors
{
    public static readonly Error NotFound =
        Error.NotFound("User.NotFound", "User was not found");

    public static readonly Error EmailTaken =
        Error.Conflict("User.EmailTaken", "Email is already in use");
}
```

Factories: `Failure`, `Validation`, `Problem`, `NotFound`, `Conflict`, `Unauthorized`, `Forbidden`. Each carries an
`ErrorType` that the API layer maps to an HTTP status.

An exception that implements `IHasError` carries an `Error` too. The exception handler of `Vulthil.SharedKernel.Api`
answers such an exception with the same problem response as a failed result with that error.

### Chaining with Bind, Map, Tap, and Match

```csharp
// Bind chains operations that return Result
Result<Order> order = await GetUser(userId)
    .BindAsync(user => CreateOrder(user));

// Map transforms the success value
Result<string> name = GetUser(userId)
    .Map(user => user.Name);

// Tap runs a side-effect without changing the result
Result<User> user = await GetUser(userId)
    .TapAsync(u => LogAccess(u));

// Match folds into a single value
string message = result.Match(
    onSuccess: () => "OK",
    onFailure: error => error.Description);
```

### Aggregating results

```csharp
Result combined = ResultExtensions.Combine(CheckName(), CheckEmail());   // Result
Result<IReadOnlyList<Item>> items = ids.Select(LoadItem).Combine();      // typed: collects the values
Result<(User, Order)> pair = GetUser(userId).Zip(GetOrder(orderId));     // exactly two
```

### Listing the errors in the type

```csharp
public closed record RescheduleDeliveryError(string Code, string Description) : Error(Code, Description); // .NET 10: abstract

[ErrorType(ErrorType.Conflict)]
public sealed record AlreadyDelivered(DateTimeOffset DeliveredAtUtc)
    : RescheduleDeliveryError("Shipment.AlreadyDelivered", "A delivered shipment cannot be rescheduled.");

Outcome<Shipment, RescheduleDeliveryError> outcome = new AlreadyDelivered(deliveredAtUtc);
```

`Outcome<TValue, TError>` is a C# union on .NET 11, so the compiler warns about a `switch` that misses an error. On .NET 10
it is a struct with `Match`, `Map` and `Bind`. See
[Result Pattern — Outcome](../result-pattern.md#outcome-the-errors-in-the-type).

`[PublicError]` on an error record makes the record part of the contract of an HTTP API. See
[Result Pattern — Send the properties of an error](../result-pattern.md#send-the-properties-of-an-error).

### Ignored results

```csharp
await orders.SaveAsync(cancellationToken);                 // warning VRES001: a failure is lost
var result = await orders.SaveAsync(cancellationToken);    // warning VRES002, when no code reads 'result'
_ = await orders.SaveAsync(cancellationToken);             // ignored on purpose
```

The package has analyzers that warn about a result that nobody reads, and about a `Value` without a check. See
[Result Pattern — Ignored Results](../result-pattern.md#ignored-results).

### Converting nullable values

```csharp
User? user = await repository.GetByIdAsync(id);
Result<User> result = user.ToResult(UserErrors.NotFound);
```

The implicit conversion from a value (`Result<User> result = user;`) throws `ArgumentNullException` when the value is
`null`, so use `ToResult` for a value that may be `null`.
