# CQRS & Pipeline Behaviors

`Vulthil.SharedKernel.Application` implements the CQRS (Command Query Responsibility Segregation) pattern with a lightweight in-process sender and configurable pipeline behaviors.

## Concepts

| Abstraction | Description |
|---|---|
| `ICommand` / `ICommand<TResponse>` | Write operation that changes state |
| `ITransactionalCommand` / `ITransactionalCommand<TResponse>` | Command executed inside a database transaction |
| `IQuery<TResponse>` | Read operation that returns data |
| `ICommandHandler<TCommand, TResponse>` | Handles a command |
| `IQueryHandler<TQuery, TResponse>` | Handles a query |
| `ISender` | Dispatches requests to their handlers |
| `IPipelineHandler<TRequest, TResponse>` | Cross-cutting middleware for the handler pipeline |

## Registration

```csharp
builder.Services.AddApplication(options =>
{
    // Scan assemblies for handlers
    options.RegisterHandlerAssemblies(typeof(Program).Assembly);

    // Scan assemblies for FluentValidation validators
    options.RegisterFluentValidationAssemblies(typeof(Program).Assembly);

    // Add pipeline behaviors: the first one registered is the outermost
    options.AddRequestLoggingPipelineBehavior();
    options.AddValidationPipelineBehavior();
    options.AddTransactionalPipelineBehavior();
});
```

Behaviors run in registration order: the first one registered is the outermost, so it runs first and sees the result
last. In this order, logging also records the requests that fail validation, and validation rejects an invalid
command before the transactional behavior opens a transaction.

### Registering from multiple assemblies

`AddApplication(Action<ApplicationOptions>)` is the host's application-composition entry point. Call it once from the project that owns the composition root, and register handler and validator assemblies from anywhere in the solution — including assemblies owned by other projects:

```csharp
builder.Services.AddApplication(options =>
{
    options.RegisterHandlerAssemblies(typeof(Program).Assembly, typeof(SomeDomainType).Assembly);
    options.RegisterFluentValidationAssemblies(typeof(Program).Assembly, typeof(SomeDomainType).Assembly);
});
```

A project that does not own the host — for example, an Infrastructure project with its own `AddInfrastructure` extension — can instead call `AddHandlers(Action<HandlerOptions>)` and `AddFluentValidation(Action<FluentValidationOptions>)` directly, registering its own assemblies additively without re-calling `AddApplication`:

```csharp
// In an Infrastructure project's own registration extension:
public static IServiceCollection AddInfrastructure(this IServiceCollection services)
{
    services.AddHandlers(o => o.RegisterHandlerAssemblies(typeof(AddInfrastructureExtensions).Assembly));
    services.AddFluentValidation(o => o.RegisterFluentValidationAssemblies(typeof(AddInfrastructureExtensions).Assembly));
    return services;
}
```

Both entry points compose safely: `ISender` and `IDomainEventPublisher` are registered with `TryAddScoped`, so calling `AddHandlers` from more than one module never duplicates or conflicts with the host's own registration — each call only scans the assemblies it was given, and handlers discovered by every call resolve side by side, one per request (see [One handler per request](#one-handler-per-request)). The same goes for validation types: a module's `AddFluentValidation` call registers only its own validators, additively alongside whatever the host or any other module already registered.

### One handler per request

A request and response type pair has exactly one handler, because `ISender` and every injected handler interface return one answer. Scanning the same assembly again — for example from `AddApplication` and from a module's `AddHandlers` — changes nothing. A second, different handler type for the same request and response throws `InvalidOperationException` at startup, naming the request, the response and both handlers, instead of silently keeping one of them and letting the scan order decide which code runs. This includes a handler that derives from another, non-abstract handler, because both implement the handler interface: make the shared base class `abstract`. Domain events are different: every `IDomainEventHandler<T>` of an event is registered and runs.

Handler discovery loads every type of each registered assembly. When a type cannot be loaded — usually because a dependency assembly is missing or has the wrong version — registration throws `InvalidOperationException` with the loader errors instead of skipping the types that failed, because a skipped handler would only surface later, as a missing service on the first request for it.

## Defining Commands and Handlers

```csharp
public sealed record CreateUserCommand(string Email) : ICommand<Result<Guid>>;

public sealed class CreateUserCommandHandler(IUserRepository users, IUnitOfWork uow)
    : ICommandHandler<CreateUserCommand, Result<Guid>>
{
    public async Task<Result<Guid>> HandleAsync(
        CreateUserCommand request, CancellationToken cancellationToken)
    {
        var user = User.Create(request.Email);
        users.Add(user);
        await uow.SaveChangesAsync(cancellationToken);
        return user.Id.Value;
    }
}
```

## Defining Queries and Handlers

```csharp
public sealed record GetUserQuery(Guid UserId) : IQuery<Result<UserDto>>;

public sealed class GetUserQueryHandler(AppDbContext db)
    : IQueryHandler<GetUserQuery, Result<UserDto>>
{
    public async Task<Result<UserDto>> HandleAsync(
        GetUserQuery request, CancellationToken cancellationToken)
    {
        var user = await db.Users
            .Where(u => u.Id == new UserId(request.UserId))
            .Select(u => new UserDto(u.Id.Value, u.Email))
            .FirstOrDefaultAsync(cancellationToken);

        return user is not null
            ? Result.Success(user)
            : Result.Failure<UserDto>(UserErrors.NotFound);
    }
}
```

### Handlers that list their errors

A command or a query can return an `Outcome<TValue, TError>` instead of a `Result`. The type then lists the errors of the
operation, and the built-in behaviors treat a failed outcome like a failed result:

```csharp
public sealed record RescheduleDeliveryCommand(Guid ShipmentId, DateTimeOffset EstimatedDeliveryUtc)
    : ITransactionalCommand<Outcome<ShipmentDto, RescheduleDeliveryError>>;

public sealed class RescheduleDeliveryCommandHandler(ShipmentsDbContext dbContext)
    : ICommandHandler<RescheduleDeliveryCommand, Outcome<ShipmentDto, RescheduleDeliveryError>>
{
    public async Task<Outcome<ShipmentDto, RescheduleDeliveryError>> HandleAsync(
        RescheduleDeliveryCommand request, CancellationToken cancellationToken)
    {
        var id = new ShipmentId(request.ShipmentId);
        var shipment = await dbContext.Shipments.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (shipment is null)
        {
            return new ShipmentNotFound(request.ShipmentId);
        }

        var outcome = shipment.RescheduleDelivery(request.EstimatedDeliveryUtc);
        if (outcome.IsSuccess)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return outcome.Map(ShipmentDto.FromModel);
    }
}
```

See [Result Pattern — Outcome](result-pattern.md#outcome-the-errors-in-the-type) for how to declare the errors.

## Pipeline Behaviors

Pipeline behaviors wrap every handler invocation, allowing you to add cross-cutting logic without modifying individual handlers.

### Validation

`ValidationPipelineBehavior` runs all registered `IValidator<TCommand>` instances before the handler executes, one after another in registration order. Each validator gets a validation context of its own, and the failures of all validators are returned together, so every failure appears once, and validators can share a scoped service, such as a `DbContext`, that allows only one operation at a time. When validation fails it short-circuits: a command returning `Result`, `Result<T>` or `Outcome<TValue, TError>` receives a failed response containing a `ValidationError`, while a command with any other response type throws a `CommandValidationException` (there is no in-band way to represent failure for a non-result response). It is a FluentValidation `ValidationException` that carries the same `ValidationError`, so `Vulthil.SharedKernel.Api` answers it with the same `400` validation problem as a failed result:

```csharp
public sealed class CreateUserCommandValidator : AbstractValidator<CreateUserCommand>
{
    public CreateUserCommandValidator()
    {
        RuleFor(x => x.Email)
            .NotEmpty()
            .EmailAddress();
    }
}
```

No additional wiring is needed – the validator is picked up automatically from the registered assemblies.

Each failure becomes one inner error of the `ValidationError`: the failure's error code is its `Code`, its message the `Description`, and its property name the `Field` (for example `Email`, `Address.Street` or `Items[0].Name`). A rule on the whole object reports no property name, so its error has no field. The API answers with the standard validation problem: `errors` lists the messages by field, and `errorCodes` lists the codes under the same keys, like in every other problem (see [Result Pattern — Mapping to HTTP Responses](result-pattern.md#mapping-to-http-responses)). A rule's default code is its validator name, such as `NotEmptyValidator`; set your own with `WithErrorCode(...)`, or take the code and the message from an `Error` with `WithError(...)`. To send camelCase field names, set FluentValidation's `ValidatorOptions.Global.PropertyNameResolver`.

### Request Logging

`RequestLoggingPipelineBehavior` logs the start and completion of requests whose response type is `Result`, `Result<T>` or `Outcome<TValue, TError>`, attaching the serialised error to the logging scope when the response is a failure. Requests with any other response type are not covered by this behavior.

### Transactional

`TransactionalPipelineBehavior` wraps `ITransactionalCommand` handlers inside a database transaction. If the handler returns a successful `Result` or `Outcome`, the transaction commits; if it returns a failed one or throws, the transaction rolls back. (The non-generic `ITransactionalCommand` marker returns `Result` and is wrapped the same way as `ITransactionalCommand<Result>`.)

```csharp
// Mark a command as transactional
public sealed record TransferFundsCommand(Guid FromAccount, Guid ToAccount, decimal Amount)
    : ITransactionalCommand<Result>;
```

After a rollback the `DbContext` tracks nothing, so the next save in the same scope cannot write what the failed command changed. Two things follow for the code that sends the command:

- Unsaved changes from before the command are part of its transaction, so a rollback drops them too. Save them before you send the command, or make them after it.
- An entity loaded before the command is no longer tracked. Load it again before you change it. A change to the old instance is not saved, and no error tells you.

A command sent while a transaction is open, for example by a consumer behind the [inbox](inbox-pattern.md), joins that transaction. If the command fails, nothing is rolled back and its changes stay tracked, so a consumer that goes on also saves the changes of the failed command. Throw in the consumer when they must not be saved.

### Behaviors of your own

`Result` and `Outcome` both implement `IOutcome`, so one behavior can handle a failure of either. With the constraint, the
behavior applies only to requests whose response can carry a failure:

```csharp
public sealed class FailureMetricsBehavior<TRequest, TResponse>(FailureMetrics metrics)
    : IPipelineHandler<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
    where TResponse : IOutcome
{
    public async Task<TResponse> HandleAsync(
        TRequest request, PipelineDelegate<TResponse> next, CancellationToken cancellationToken = default)
    {
        var response = await next(cancellationToken);
        if (response.IsFailure)
        {
            metrics.Record(response.Error.Code);
        }

        return response;
    }
}
```

Register it with `options.AddOpenPipelineHandler(typeof(FailureMetricsBehavior<,>))`.

### Domain event pipeline

Domain events have a pipeline of their own: an `IDomainEventPipelineHandler<TDomainEvent>` wraps all the handlers of
one event type, as described in [Domain Modeling](domain-modeling.md). Register the built-in logging behavior, which
logs when each event starts and completes, or an open-generic behavior of your own:

```csharp
builder.Services.AddApplication(options =>
{
    options.RegisterHandlerAssemblies(typeof(Program).Assembly);
    options.AddDomainEventLoggingPipelineBehavior();
    options.AddOpenDomainEventPipelineHandler(typeof(DomainEventMetricsBehavior<>));
});

public sealed class DomainEventMetricsBehavior<TDomainEvent> : IDomainEventPipelineHandler<TDomainEvent>
    where TDomainEvent : IDomainEvent
{
    public async Task HandleAsync(
        TDomainEvent domainEvent,
        DomainEventPipelineDelegate next,
        CancellationToken cancellationToken = default)
    {
        // Work before the handlers run
        await next(cancellationToken);
        // Work after every handler succeeded
    }
}
```

Like the request behaviors, the first one registered is the outermost. A project that does not own the host
registers its own with `services.AddOpenDomainEventPipelineHandler(typeof(...))`.

## Dispatching Requests

Inject `ISender` into your API endpoints or controllers:

```csharp
app.MapPost("/users", async (CreateUserCommand command, ISender sender) =>
{
    var result = await sender.SendAsync(command);
    return result.ToIResult();
});
```

### Direct handler injection

You can also inject the handler interface directly. The resolved instance is the same pipeline-wrapped handler that `ISender` would dispatch to, so behaviors (validation, logging, transactions, custom ones) apply uniformly either way.

```csharp
app.MapPost("/users", async (
    CreateUserCommand command,
    ICommandHandler<CreateUserCommand, Result<Guid>> handler) =>
{
    var result = await handler.HandleAsync(command);
    return result.ToIResult();
});
```

The interfaces you can inject are `IHandler<TRequest, TResponse>`, `ICommandHandler<TCommand, TResponse>`, `ICommandHandler<TCommand>` (for `Result`-returning commands) and `IQueryHandler<TQuery, TResponse>`. The concrete handler implementation is *not* registered as a DI service — there is no way to bypass the pipeline by injecting the concrete type.

## Behaviors across assemblies

Pipeline behaviors are composed when a handler is resolved, so a behavior applies to every handler, whether the handler was registered before or after it. Different assemblies may register handlers and behaviors independently — all behaviors registered before `BuildServiceProvider` apply to all handlers resolved afterwards.

Behaviors nest in registration order across all calls: a behavior registered after `AddApplication` runs inside the behaviors that `AddApplication` registered, and one registered before `AddApplication` runs outside them. Registering the same behavior type again keeps its first position.

```csharp
// In an Infrastructure assembly:
services.AddOpenPipelineHandler(typeof(MyCustomBehavior<,>));
```
