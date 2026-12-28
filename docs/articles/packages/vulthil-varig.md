# Vulthil.Varig

Connects [Varig](https://github.com/Vulthil/Varig) durable workflows to a `Vulthil.SharedKernel` application. A
command handler starts a workflow with the unit of work's save, and a domain event can start a workflow or wake one
that waits for it. All of them run through the shared outbox, so a workflow sees only data that committed.

## When to use

- A command saves data and starts the workflow that carries it on, such as an order and its payment and shipping
  steps, and the workflow must start if, and only if, the data commits.
- A domain event, such as `OrderPlaced`, should start a workflow, or a workflow waits for a domain event, such as
  `PaymentCaptured`.

## Starting a workflow from a command

`IWorkflowStarter.Start<TWorkflow>(workflowId, input)` adds the run to the shared outbox. The unit of work's next save
stores it with the command's changes, in the same transaction, and the outbox relay creates the run after the commit.

```csharp
public sealed class PlaceOrderCommandHandler(IOrdersDbContext dbContext, IWorkflowStarter workflows)
    : ICommandHandler<PlaceOrderCommand, Result<Guid>>
{
    public async Task<Result<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken cancellationToken = default) =>
        await Order.Place(command.Description)
            .Tap(order => dbContext.Orders.Add(order))
            .Tap(order => workflows.Start<OrderWorkflow>(order.Id.Value.ToString(), new OrderInput(order.Id.Value)))
            .TapAsync(_ => dbContext.SaveChangesAsync(cancellationToken))
            .MapAsync(order => order.Id.Value);
}
```

- `Start` does not write by itself. A command that never saves, or whose transaction rolls back, starts no run.
- An unregistered workflow, an input of the wrong type or an id that contains `':'` throws in `Start`, inside the
  command. Varig keeps `':'` for the ids of child workflows.
- The run is created as of the command: its `CreatedAt` is the time of `Start`. An event that the run waits for and that
  arrives between the commit and the relay reaches the run.
- The relay creates the run a moment after the commit. When a run with the same id is stored, the relay keeps it and
  creates no second one, so a relay that dispatches the start again changes nothing. When the stored run is a run of
  another workflow, the start fails.
- A start that fails more often than the outbox allows (`OutboxProcessingOptions.MaxRetries`) stays in the outbox as
  failed, and no run is created.

`IWorkflowClient.StartAsync` is still the way to start a run outside a unit of work, such as from an endpoint that saves
nothing else.

## Starting a workflow from a domain event

`StartOn<TDomainEvent, TWorkflow>` adds a domain event handler that starts a run for each event. The shared outbox
dispatches a domain event after the save that raised it commits, so the run exists only if the save did.

```csharp
builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddWorkflow<InvoiceWorkflow>()
    .UseSharedKernel(kernel => kernel
        .StartOn<OrderPlaced, OrderWorkflow>(placed => placed.OrderId.ToString(), placed => new OrderInput(placed.OrderId))
        .StartOn<OrderPlaced, InvoiceWorkflow>(placed => $"{placed.OrderId}-invoice", placed => new InvoiceInput(placed.OrderId))));
```

- The id selector must give the same id for the same event: the outbox can dispatch an event again, and the start
  keeps a stored run with the same id. When the stored run is a run of another workflow, the event's outbox row fails.
- Each `StartOn` adds one handler, so one event can start several workflows.
- `StartOn` gives the event to the input selector only. A workflow that also waits for the event does not get it. For
  such a workflow, see [Starting a workflow with an event that it waits for](#starting-a-workflow-with-an-event-that-it-waits-for).

## Waking a workflow with a domain event

`WakeOn<TDomainEvent>` gives each domain event to the workflows that wait for it, as `IWorkflowClient.ReceiveEventAsync`
gives an event from a broker. Varig finds the waiting workflows by the event type and the correlation key, which the
selector of `AddEvent` reads.

```csharp
builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddEvent<PaymentCaptured>(captured => captured.OrderId.ToString())
    .UseSharedKernel(kernel => kernel
        .WakeOn<PaymentCaptured>(captured => captured.PaymentId.ToString())));
```

- The selector gives the event's own id, the same each time the outbox dispatches the event. Varig derives the stored
  event's id from it, so an event that the outbox dispatches again wakes no second wait.
- An event published after a run was created and not yet used by the run reaches the run, so an event that comes before
  the workflow waits for it is kept.
- A malformed event, with a `null` correlation key, fails the outbox row; the outbox tries it again and then keeps it as
  failed.

## Starting a workflow with an event that it waits for

A saga can wait for several events that come in any order, and the first one must start it. Register each event that can
come first with Varig's `StartOnEvent`, and give the domain events to Varig with `WakeOn`:

```csharp
builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderSaga>()
    .AddEvent<OrderConfirmed>(confirmed => confirmed.OrderId.ToString())
    .AddEvent<PaymentCaptured>(captured => captured.OrderId.ToString())
    .StartOnEvent<OrderConfirmed, OrderSaga>(confirmed => confirmed.OrderId)
    .StartOnEvent<PaymentCaptured, OrderSaga>(captured => captured.OrderId)
    .UseSharedKernel(kernel => kernel
        .WakeOn<OrderConfirmed>(confirmed => confirmed.OrderId.ToString())
        .WakeOn<PaymentCaptured>(captured => captured.PaymentId.ToString())));
```

- The first event starts the run, and Varig stores the event for it. The run takes the event at its wait.
- The event's correlation key becomes the run's id, and the selector makes the run's input. For another id, use
  Varig's `StartOnEvent` with two selectors.
- An event for a run that exists starts no second run.
- Use `StartOn` when the workflow does not wait for the event, and `StartOnEvent` with `WakeOn` when it does. Do not use
  both for the same event and workflow.

The [Orders sample](https://github.com/Vulthil/Vulthil.SharedKernel/tree/main/samples/Orders) has such a saga: an order
ships when the customer checked it out and paid, whichever comes first.

## Canceling and deleting runs

`IWorkflowClient.CancelAsync` cancels a run. Varig deletes a finished run after `FinishedRunRetention` (30 days by
default), or at once with `IWorkflowClient.DeleteRunAsync`. The outbox can dispatch a start or a domain event again
after that:

- A start from `Start` or `StartOn` keeps a canceled or finished run with the same id, and creates no second run.
- A start for a run that Varig deleted creates a new run. The relay dispatches a start again only when it could not
  mark the row as relayed after the dispatch, such as after a crash. So this can only happen to a run that finishes
  and is deleted a moment after the relay creates it.
- A domain event from `WakeOn` for a canceled or finished run wakes nothing, and its outbox row succeeds. With
  `StartOnEvent`, an event for a run that Varig deleted starts a new run.

## Tracing

Varig reports its spans on the activity source `VarigTelemetry.ActivitySourceName`. Add it to the application's tracing:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(VarigTelemetry.ActivitySourceName));
```

- A run that a command starts keeps the trace of the command. The outbox stores the run with its trace, so the run's
  executions show in the command's trace after the relay.
- A run that `StartOn` starts is in the trace that dispatched the domain event. With the outbox's `EnableTracing` on
  (the default), that is the trace of the save that raised the event.
- The execution that takes a domain event from `WakeOn` links to the trace that dispatched the event.

## Setup

`UseSharedKernel` needs the outbox of a `DbContext` (`EnableOutboxProcessing`) and the domain event handlers
(`AddApplication`):

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default")
    .EnableOutboxProcessing());

builder.Services.AddApplication(application => application.RegisterHandlerAssemblies(typeof(PlaceOrderCommandHandler).Assembly));

builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .UseSharedKernel());
```

Varig keeps its runs in a store of its own, such as `Varig.Npgsql`. See the Varig documentation for the stores.

## Integration tests

`Vulthil.xUnit` resets the database between tests, but Varig's background services do not pause for it by themselves. A
workflow that still saves its last step can then deadlock with the reset. Pause them in the test factory:

```csharp
PauseDuringReset(type => type.Assembly == typeof(VarigBuilder).Assembly);
```

See [Pausing other hosted services](../testing.md#pausing-other-hosted-services).

## Stored data

The outbox stores each start as a domain event of the type `Vulthil.Varig.WorkflowStartRequested`, with the run as JSON.
A start that is still in the outbox during a deploy is read back by the new version, so the type name and the JSON stay
readable from one version of this package to the next. Varig keeps the JSON of a run readable from one version of
Varig to the next.

A domain event that wakes a workflow is stored by Varig under an event id that Varig derives from the event name and
the id that the `WakeOn` selector gives. Keep the selector's id the same for an event from one version to the next, so
an event that the outbox dispatches again after a deploy still wakes no second wait.
