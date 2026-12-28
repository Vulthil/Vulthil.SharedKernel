# Vulthil.Varig.Messaging

Runs [Varig](https://github.com/Vulthil/Varig) durable workflows on the `Vulthil.Messaging` bus. The messages that a
workflow sends leave Varig's outbox through the application's `Vulthil.Messaging` transport, and a `Vulthil.Messaging`
consumer gives the events that a queue receives to the workflows that wait for them.

## When to use

- An application that uses `Vulthil.Messaging` runs Varig workflows that send messages or wait for events, and the
  workflows should use the same broker, exchanges and consumers as the rest of the application.

## Sending

`UseVulthilMessaging` makes the bus Varig's message transport. Varig keeps every message that a workflow sends
(`context.SendAsync`) in its own outbox, and its relay hands each one to the bus after the workflow step that sent it
was saved.

```csharp
builder.AddMessaging(messaging => messaging.UseRabbitMq());

builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddMessage<ShipOrder>()
    .AddMessage<OrderPaid>()
    .UseVulthilMessaging(bus => bus.SendTo<ShipOrder>(new Uri("queue:shipping"))));
```

- A message is published, like any `IPublisher.PublishAsync`, to the exchange of its type. A publish that no queue
  receives is dropped by the broker.
- `SendTo<TMessage>(address)` sends every message of that type to one endpoint instead. A send to a queue that does not
  exist fails on RabbitMQ, so the message stays in Varig's outbox and Varig sends it again later.
- A message keeps Varig's message id, `{WorkflowId}:{Name}`. Varig sends a message again after a crash, and an inbox
  (`AddIdempotentInbox`) on the receiving side drops the copy.
- The `varig-workflow-id` header holds the id of the workflow that sent the message.
- Varig sends a message inside its `send` span, in the trace of the run. So the publish span of `Vulthil.Messaging` is
  in that trace too. To see Varig's spans, add `VarigTelemetry.ActivitySourceName` to the application's tracing.
- The publish filters of `Vulthil.Messaging` do not run for these messages. So `AddTransactionalOutbox` never stores a
  message that Varig's outbox already stores, and a filter that adds headers does not add them here.
- `UseVulthilMessaging` replaces any other Varig transport, such as `Varig.RabbitMq`.

## Receiving events

`AddWorkflowEvent<TEvent>()` adds a consumer to a queue that gives each event to `IWorkflowClient.ReceiveEventAsync`.
Varig finds the waiting workflows by the event type and the correlation key, which the selector of `AddEvent` reads.

```csharp
builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();
    messaging.ConfigureQueue("orders-workflows", queue =>
    {
        queue.AddWorkflowEvent<PaymentReceived>();
        queue.UseDeadLetterQueue();
    });
});

builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddEvent<PaymentReceived>(payment => payment.OrderId.ToString()));
```

- Varig gives the event an id from the event name and the message id, so a redelivered message wakes no second wait.
  Varig keeps the stored event while an unfinished run can still match it, also when `FinishedRunRetention` deletes
  old runs.
- An event for a canceled or finished run wakes nothing, and the delivery succeeds.
- An event can also start the workflow that waits for it. Register it with Varig's `StartOnEvent` too: the first event
  starts the run, and the run takes the event at its wait.
- The execution that takes the event links to the trace in which the consumer received it.
- A store failure is tried again: 10 times by default, after 1 second, doubling up to 5 minutes. Pass
  `AddWorkflowEvent<TEvent>(retry => ...)` to set another policy. The consumer has its own policy, so the queue's
  `UseRetry` does not apply to it.
- A malformed event, with a `null` correlation key or a selector that throws, fails at once with an
  `ArgumentException`, which is never tried again, whatever the policy. An event of `StartOnEvent` fails in the same way
  when a run of another workflow has its id.
- A delivery that fails for good publishes a `Fault<TEvent>` and goes to the queue's dead-letter queue. Without
  `UseDeadLetterQueue`, the broker drops it.

## Testing

With `UseTestHarness`, the messages that workflows send appear in `ITestHarness.Published<T>()` and `Sent<T>()`. To run
the workflows in a test, `Varig.Testing`'s `WorkflowTestHost` takes the harness's `ITransportPublisher` and
`ITransportSendEndpointProvider` as services, and its `RunUntilIdleAsync` hands the sent messages to the harness.
