# Messaging

The messaging packages provide a transport-agnostic abstraction for asynchronous communication between services, with first-class support for RabbitMQ.

## Package Responsibilities

| Package | Role |
|---|---|
| `Vulthil.Messaging.Abstractions` | Consumer and publisher interfaces – reference this from domain/application projects |
| `Vulthil.Messaging` | Queue registration, consumer wiring, hosted orchestration, and the transport-author SDK (`Vulthil.Messaging.Transport`) |
| `Vulthil.Messaging.RabbitMq` | RabbitMQ transport implementation |
| `Vulthil.Messaging.Outbox` | Saves published and sent messages in the database transaction, see [Outbox Pattern](outbox-pattern.md#transactional-bus-publish-outbox) |
| `Vulthil.Messaging.Inbox` and its stores (`.Relational`, `.Cosmos`) | Skips messages that a consumer already handled, see [Inbox Pattern](inbox-pattern.md) |
| `Vulthil.Messaging.TestHarness` | In-memory transport for integration tests |

The `Vulthil.Messaging.Transport` namespace is a *build-your-own-transport* SDK — see
[Writing a Custom Transport](#writing-a-custom-transport).

## Defining Consumers

### One-way consumer

```csharp
public sealed class OrderCreatedConsumer : IConsumer<OrderCreatedEvent>
{
    public Task ConsumeAsync(
        IMessageContext<OrderCreatedEvent> messageContext,
        CancellationToken cancellationToken = default)
    {
        var order = messageContext.Message;
        // Process the event
        return Task.CompletedTask;
    }
}
```

### Request/reply consumer

```csharp
public sealed class GetOrderConsumer : IRequestConsumer<GetOrderRequest, OrderDto>
{
    public Task<OrderDto> ConsumeAsync(
        IMessageContext<GetOrderRequest> messageContext,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new OrderDto());
    }
}
```

The request consumer keeps its strongly-typed `Task<TResponse>` contract — the requester
on the other side will receive a typed `Result<TResponse>`.

## Registering Queues and Consumers

Registration happens in the composition root using the `AddMessaging` builder. Queue
definitions and message configurations are first loaded eagerly from `IConfiguration`,
then merged with whatever code-side calls add; code wins on conflict.

```csharp
builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();

    messaging.ConfigureQueue("order-events", queue =>
    {
        queue.AddConsumer<OrderCreatedConsumer>();
        queue.UseRetry(retry =>
        {
            retry.Exponential(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
            retry.UseJitter(0.2);
        });
        queue.UseDeadLetterQueue();
    });

    messaging.ConfigureQueue("order-requests", queue =>
    {
        queue.AddRequestConsumer<GetOrderConsumer>();
    });
});
```

`UseRabbitMq()` reads the connection string `ConnectionStrings:rabbitMq`. Pass another name with
`UseRabbitMq("my-broker")`, see
[Connection](packages/vulthil-messaging-rabbitmq.md#connection).

A queue name can be configured in more than one place, for example by two modules: every `ConfigureQueue` call
with that name adds to the same queue. A consumer runs once per delivery. Registering the same consumer again with
equal retry settings has no effect, and registering it with a different retry policy throws during configuration.
Retry policies compare by their settings. A second queue-level `UseRetry` follows the same rule; a default retry
policy bound from configuration is still replaced by code. Registering the same request consumer on the same queue
again also has no effect.

## Publishing Messages

Inject `IPublisher` to send one-way messages, or `IRequester` for request/reply:

```csharp
public sealed class PlaceOrderHandler(IPublisher publisher)
{
    public async Task HandleAsync(PlaceOrderCommand command, CancellationToken ct)
    {
        // ... create order ...
        await publisher.PublishAsync(new OrderCreatedEvent(order.Id), cancellationToken: ct);
    }
}
```

> **Delivery guarantees.** Publishing uses RabbitMQ publisher confirms: the call awaits the
> broker's acknowledgement and throws if the message is nacked, so a publish the broker never
> accepted does not report success. `Publish` (pub/sub over a fanout/topic exchange) is *not*
> mandatory — zero subscribers is normal — whereas `Send` (point-to-point) *is* mandatory, so a
> missing destination queue surfaces as a failure rather than being silently dropped. A consumer
> hands a failed message to the retry queue under the same rules (see
> [When the broker does not store the retry copy](#when-the-broker-does-not-store-the-retry-copy)).

`IPublisher` and `ISendEndpointProvider` are scoped, because the publish filters run in the caller's scope. A
singleton or a hosted service creates a scope (`IServiceScopeFactory.CreateAsyncScope()`) and resolves them from it.

### Publishing from inside a consumer

`IMessageContext` exposes `PublishAsync` directly, so consumers can emit follow-up
messages without injecting `IPublisher`. The outgoing message gets its correlation
metadata from the incoming one automatically: `CorrelationId` is copied, `ConversationId`
is copied (when the incoming message has none, its `CorrelationId` is used), and
`InitiatorId` is set to the incoming message's `MessageId`, so each message names the
message that caused it. The optional `configure` callback runs after this, so explicit
values override the inherited ones. The inherited `CorrelationId` wins over the
`UseCorrelationId` selector of the message type, so call `SetCorrelationId` in the callback
when the message needs another one.

```csharp
public sealed class OrderCreatedConsumer : IConsumer<OrderCreatedEvent>
{
    public async Task ConsumeAsync(
        IMessageContext<OrderCreatedEvent> ctx,
        CancellationToken cancellationToken = default)
    {
        // CorrelationId and ConversationId come from ctx; InitiatorId is ctx.MessageId
        await ctx.PublishAsync(new InventoryReserveRequested(ctx.Message.OrderId));

        // Or override specific fields explicitly
        await ctx.PublishAsync(new ShippingScheduled(ctx.Message.OrderId), c =>
        {
            c.SetCorrelationId("new-correlation");
            c.AddHeader("priority", "high");
            return ValueTask.CompletedTask;
        });
    }
}
```

`IMessageContext.CancellationToken` exposes the delivery's cancellation token for
handlers that want to observe it alongside the explicit method parameter.

### Header values on the consume side

The custom headers of a Vulthil envelope and of an outbox-relayed publish travel as JSON, and the
consume side turns them into CLR primitives in `IMessageContext.Headers`: strings arrive as
`string`, booleans as `bool`, and numbers as `int`, `long`, or `double` (the narrowest that
represents the value). A header published as `AddHeader("tenant", "acme")` is the string `"acme"`
again in the consumer. Values without a JSON primitive form keep their JSON shape: objects and
arrays surface as `JsonElement`, and types JSON serializes as strings (e.g. `Guid`,
`DateTimeOffset`) surface as that string.

A header can hold any value that the message serializer can write as JSON, also through the
[transactional outbox](outbox-pattern.md#transactional-bus-publish-outbox). A consumer can forward the
headers it received with `AddHeaders(context.Headers)`. The RabbitMQ transport also writes each header
as an AMQP header, for broker tools and for consumers that do not read the envelope. AMQP has no type
for some values, such as a `Guid`, a `DateTimeOffset`, a `ulong`, a record, or a `decimal` with too
many digits. The AMQP header then holds the JSON form of the value: a string, a number, a table or a
list.

A bare-AMQP message from a non-Vulthil producer carries its headers as AMQP field values instead.
The RabbitMQ client delivers a string header as a UTF-8 byte array, and the consume side turns it
back into a `string`. Every other value keeps the type the client gives it (for example `int`,
`long`, `bool`, `short` or `decimal`), and a nested AMQP table or array surfaces as a
`Dictionary<string, object?>` or a `List<object?>` whose values follow the same rules.

`IMessageContext.Headers` holds custom headers only. The reserved metadata keys of `MessageHeaders`
(`ConversationId`, `InitiatorId`, `SourceAddress`, `DestinationAddress`, `ResponseAddress` and
`FaultAddress`) surface as the typed context properties instead, on every path — also when a
bare-AMQP producer sends them as AMQP headers. The key of a [delivery time](#delayed-messages) is
reserved too, and a consumer does not see it at all.

## Point-to-point Send

`IPublisher.PublishAsync` fans a message out via its per-type exchange to any number of
interested consumers. When you need to address a single, named destination — typically
a specific queue on a specific service — use `ISendEndpoint` instead. Sends route
through the broker's default exchange using the destination queue name as the routing
key; topology for that queue is owned by the receiving service and is not declared by
the sender.

Inject `ISendEndpointProvider` and resolve an endpoint by `Uri`:

```csharp
public sealed class OrderRouter(ISendEndpointProvider sendEndpoints)
{
    public async Task RouteAsync(PlaceOrderCommand command, CancellationToken ct)
    {
        var endpoint = await sendEndpoints.GetSendEndpointAsync(new Uri("queue:order-commands"), ct);
        await endpoint.SendAsync(command, ct);
    }
}
```

The default address scheme is `queue:<name>`. Absolute `amqp://`, `amqps://`, and
`rabbitmq://` URIs are also recognized — the queue name is taken from the path. Endpoints
are cached per `Uri` by the provider for the lifetime of the bus.

`MessageConfiguration<T>.CorrelationIdFormatter` still applies on the send path; the
`Exchange` and `RoutingKeyFormatter` settings are intentionally ignored because the
URI is authoritative for the destination.

### Sending from inside a consumer

`IMessageContext` exposes `SendAsync` directly, and it sets `CorrelationId`,
`ConversationId` and `InitiatorId` on the outgoing message the same way as `PublishAsync`:

```csharp
public sealed class OrderCreatedConsumer : IConsumer<OrderCreatedEvent>
{
    public async Task ConsumeAsync(
        IMessageContext<OrderCreatedEvent> ctx,
        CancellationToken cancellationToken = default)
    {
        await ctx.SendAsync(
            new Uri("queue:fulfillment-commands"),
            new FulfillOrderCommand(ctx.Message.OrderId));
    }
}
```

## Delayed Messages

Set a delivery time to let consumers get a message only later. The broker takes the message at once and holds it
until then:

```csharp
await publisher.PublishAsync(
    new PaymentReminder(order.Id),
    context =>
    {
        context.SetDeliveryTime(DateTimeOffset.UtcNow.AddHours(24));
        return ValueTask.CompletedTask;
    },
    ct);
```

`ISendEndpoint.SendAsync` and the `PublishAsync` and `SendAsync` of a consumer's `IMessageContext` take the same
setting.

**What the broker needs:**

- **RabbitMQ 4.4 or later.** The transport reads the product and the version that the broker reports, and a publish
  with a delivery time throws `NotSupportedException` on an older version and on another broker, such as LavinMQ. These
  brokers ignore the setting and would deliver the message at once. In an Aspire AppHost, `AddRabbitMQ` starts
  RabbitMQ 4.4 from `Aspire.Hosting.RabbitMQ` 17.0; with an older package, set the version with `WithImageTag`.
- **The same version on every node of a cluster.** The transport sees only the version of the node that it is connected
  to. Upgrade every node before you set a delivery time: until then the cluster can deliver the message at once.
- **A quorum queue**, which is the default type of a queue here (`IsQuorum`). A classic queue delivers the message at
  once. The publisher cannot see the type of the queues that get the message, so the consumer reports it: the bus logs
  warning 1115 when a message arrives more than five seconds before its delivery time, once for each channel. The
  message is processed.

**What to know:**

- A message that waits cannot be canceled. Let the consumer check that the message is still needed, for example that
  the order is still not paid.
- The order holds only between messages without a delivery time. Such a message passes the ones that wait, also in a
  queue with a single active consumer and in a partitioned queue.
- The delivery time is the earliest moment. The clock of the broker decides, and a message that is due still waits for
  the messages ahead of it and for a free consumer.
- The time is absolute and counts in whole milliseconds; a finer value rounds up. A time that is not in the future
  delivers the message at once.
- The [transactional outbox](outbox-pattern.md#transactional-bus-publish-outbox) keeps the time, so it counts from the
  publish call and not from the commit.
- A retry waits only for the retry delay. Fault messages carry no delivery time.
- A message that waits counts toward a queue length limit, but not as a ready message. The management API lists it
  under `messages_delayed`.
- A request cannot have a delivery time: `SetDeliveryTime` throws in the callback of `RequestAsync`, because the
  requester waits for the reply.
- The bus does not [re-create a changed queue](#re-creating-changed-queues) while the queue holds such a message.

In a test, the [test harness](testing.md#messages-with-a-delivery-time) holds the message on the registered
`TimeProvider`, so a fake clock can move the time.

## Consume Filters

Consume filters wrap the consumer invocation, allowing cross-cutting concerns
(logging, validation, scoped resource management, telemetry, etc.) to be composed
without modifying transport or consumer code. They mirror the ASP.NET Core
middleware shape:

```csharp
public sealed class LoggingConsumeFilter<TMessage> : IConsumeFilter<TMessage>
    where TMessage : notnull
{
    private readonly ILogger<LoggingConsumeFilter<TMessage>> _logger;

    public LoggingConsumeFilter(ILogger<LoggingConsumeFilter<TMessage>> logger)
        => _logger = logger;

    public async Task ConsumeAsync(IMessageContext<TMessage> context, ConsumeDelegate<TMessage> next)
    {
        _logger.LogInformation("Consuming {Type} (correlation={CorrelationId})",
            typeof(TMessage).Name, context.CorrelationId);
        try
        {
            await next(context);
            _logger.LogInformation("Consumed {Type}", typeof(TMessage).Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Consume of {Type} failed", typeof(TMessage).Name);
            throw;
        }
    }
}
```

### Registering filters

```csharp
builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();

    // Open-generic — applies to every message type
    messaging.AddOpenConsumeFilter(typeof(LoggingConsumeFilter<>));

    // Closed-generic — applies only to OrderCreatedEvent
    messaging.AddConsumeFilter<OrderValidationFilter>();

    messaging.ConfigureQueue("order-events", queue =>
    {
        queue.AddConsumer<OrderCreatedConsumer>();
    });
});
```

Filters are resolved for each attempt of each consumer, from the same scope as that
consumer, so they may depend on scoped services (e.g. a `DbContext`).
Multiple filters compose in registration order — the first registered is the
outermost.

The filters run once for each consumer of a message. `IMessageContext.ConsumerType` is the
type of the consumer that the current run is for, so a filter that keeps state for each
consumer can tell them apart. It is `null` when a transport does not set it.

### Short-circuiting

A filter may skip calling `next` to reject a message:

```csharp
public sealed class TenantGate<TMessage> : IConsumeFilter<TMessage>
    where TMessage : notnull
{
    public Task ConsumeAsync(IMessageContext<TMessage> context, ConsumeDelegate<TMessage> next)
    {
        if (context.Headers.TryGetValue("Tenant", out var t) && t is "blocked")
        {
            // Don't invoke next — consumer is skipped, delivery is acked normally.
            return Task.CompletedTask;
        }
        return next(context);
    }
}
```

For request/reply consumers, short-circuiting causes the requester to receive a
`Result<TResponse>` failure (with an explanatory error) instead of timing out.

### Built-in filters

`AddMessaging` registers a default open-generic `LoggingConsumeFilter<TMessage>` as
the outermost filter in the pipeline. It emits structured Debug logs at consume
entry/exit and a Warning log on uncaught exceptions, with timing information:

```
dbug: Consuming Acme.Orders.OrderCreatedEvent (messageId=..., correlationId=...)
dbug: Consumed Acme.Orders.OrderCreatedEvent (messageId=...) in 12ms
```

User-registered filters compose INSIDE the defaults, so the logging filter wraps
every other filter and the consumer itself.

Toggle the built-in filter with the `ConsumeFilters` options, from configuration under
`Messaging:Options:ConsumeFilters`:

```json
{
  "Messaging": {
    "Options": {
      "ConsumeFilters": { "EnableLogging": false }
    }
  }
}
```

Or in code:

```csharp
m.ConfigureMessagingOptions(opts => opts.ConsumeFilters.EnableLogging = false);
```

The toggle is applied when `AddMessaging` composes the pipeline: a disabled filter is
never registered in DI at all (there is no per-delivery flag check), so flipping the
flag after registration has no effect.

### Idempotent receivers (inbox)

`Vulthil.Messaging.Inbox` ships a consume filter that deduplicates redelivered
messages on top of at-least-once delivery. The consumer invocation is handed to an
`IIdempotencyStore`, which owns the unit: with a transactional (relational) store the
processed-marker and the consumer's writes commit atomically — exactly-once
processing — while a store without cross-partition transactions (e.g. Cosmos) is
effectively-once. Every consumer of a message has its own marker, so a duplicate is
skipped for each consumer separately. Opt a message type in with `AddIdempotentInbox<TMessage>()`. See
the [Inbox Pattern](inbox-pattern.md) article for the full design.

## Publish Filters

A publish filter wraps every outgoing publish and send, the way a consume filter wraps a
delivery. Implement `IPublishFilter` and register it with `AddPublishFilter<TFilter>()`:

```csharp
public sealed class TenantHeaderFilter(ITenantContext tenant) : IPublishFilter
{
    public Task PublishAsync(PublishFilterContext context, PublishFilterDelegate next)
    {
        context.Context.AddHeader("tenant", tenant.Id);
        return next(context);
    }
}

builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();
    messaging.AddPublishFilter<TenantHeaderFilter>();
});
```

- Filters run in registration order: the first one registered is the outermost.
- A filter is resolved from the caller's scope, so it can depend on scoped services such as a
  `DbContext`.
- The same filter sees publishes and sends. `context.Kind` (`PublishKind.Publish` or
  `PublishKind.Send`) tells them apart, and `context.DestinationAddress` holds the destination
  of a send.
- A filter can short-circuit the pipeline by not calling `next`. The transactional outbox does
  this while a database transaction is open: it captures the message into the database instead
  of sending it. With no open transaction, it calls `next` and the message is sent directly.
  Register a filter that must see every outgoing message before `AddTransactionalOutbox()` (see
  [Outbox Pattern](outbox-pattern.md)).
- A request (request/reply) does not pass through the publish filters.

## Ordered Processing (per-aggregate)

Without ordering controls a queue processing messages concurrently does not preserve
order. `UsePartitioner<TMessage>` restores **per-aggregate ordering**: deliveries that
share a partition key are processed one at a time and in publish order, while deliveries
with different keys run concurrently.

```csharp
builder.AddMessaging(m =>
{
    m.UseRabbitMq();

    // Order OrderUpdated deliveries per OrderId across 16 lanes.
    m.UsePartitioner<OrderUpdated>(partitionCount: 16, ctx => ctx.Message.OrderId.ToString());

    m.ConfigureQueue("orders", q => q.AddConsumer<OrderUpdatedConsumer>());
});
```

Or omit the selector to key on `CorrelationId` instead (the natural key when it carries
the aggregate id). This is equivalent to passing `ctx => ctx.CorrelationId`:

```csharp
m.UsePartitioner<OrderUpdated>(16);
```

Share one `Partitioner` across several message types to serialize messages correlated
to the same key regardless of their type (e.g. a saga). The selector is optional here too
and defaults to `CorrelationId`:

```csharp
var orders = new Partitioner(16);
m.UsePartitioner<OrderUpdated>(orders);
m.UsePartitioner<OrderShipped>(orders);
```

### One partition registration per message type

A message type is partitioned one way, so every `UsePartitioner<T>` call for the same `T`
— from any module — must agree. Repeating a call with the same `Partitioner` instance (or
the same partition count) and the same key selector (the same method on the same target,
such as one static lambda) changes nothing. Any other second call throws
`InvalidOperationException` at startup instead of silently replacing the first, which would
drop the ordering the first call relies on. Two lambdas with the same body in two modules
are two different selectors, and the shorthand differs from an explicit
`ctx => ctx.CorrelationId`, so partition a message type in one place.

### How it works

Ordering is enforced by the RabbitMQ transport, not a consume filter. When a queue
consumes a partitioned message type, its worker:

1. Receives deliveries from a **single channel in FIFO order** (`consumerDispatchConcurrency = 1`),
   so the partition key is read and the delivery assigned to its lane in arrival order.
2. Hands each delivery to the key's lane and immediately returns, so the next delivery is
   laned in order while lanes process **concurrently** (cross-key parallelism).
3. **Acknowledges each message when its lane finishes** (deferred ack). `PrefetchCount`
   bounds the number of in-flight deliveries, and the partition count sets the number of
   lanes. Both limit the effective parallelism.

Notes:

- For a partitioned queue, `ConcurrencyLimit` does not drive dispatch (it is forced to
  ordered single dispatch); tune throughput with `PrefetchCount` and the partition count instead.
- A key always uses the same lane, and several keys can share one. A slow message then also
  holds back the other keys of its lane.
- A delivery whose selected key is `null` or empty is processed without lane
  serialization (it still runs off the receive loop, so it does not block ordering of
  other keys).
- The partition count affects only fan-out (how many distinct keys progress at once),
  never correctness. The lane hash is in-process, so a key's lane need not be stable
  across processes.
- The partitioner orders deliveries **within one process**. Ordering across load-balanced
  consumer instances additionally requires a single active consumer (see *Ordering across
  instances* below), which partitioned queues enable automatically.
- **Failure path:** a partitioned queue retries **in-memory** automatically — the consumer
  is re-invoked in-process while the delivery (and its lane) is held — so a failing message
  cannot be overtaken by a later same-key message. See *Retries* below.
- **Stopping:** the lanes finish the deliveries in progress and ack them before the channel
  closes. A delivery that waits on its lane does not start, and neither do the later
  deliveries of its key; the next instance gets them in order. See *Stopping Consumers* below.

### Ordering across instances (single active consumer)

The partitioner serializes same-key deliveries inside a single process. When the same queue is
consumed by several load-balanced instances, the broker round-robins deliveries between them and
same-key messages can again be processed concurrently. RabbitMQ's **single active consumer**
closes that gap: the broker keeps exactly one consumer active and promotes a standby consumer only
if the active one disconnects, so the queue's deliveries go to one consumer in order and the queue
fails over without manual intervention. Processing stays in order only while that consumer handles
one delivery at a time (see the first note below).

Partitioned queues turn this on automatically. Any queue can opt in explicitly:

```csharp
m.ConfigureQueue("orders", q =>
{
    q.UseSingleActiveConsumer();
    q.AddConsumer<OrderUpdatedConsumer>();
});
```

Notes and trade-offs:

- **Order needs one delivery at a time.** A partitioned queue handles one delivery at a time per
  key. On any other queue, keep `ConcurrencyLimit` at 1 (the default): with a higher limit the
  active consumer runs several handlers at the same time, and a later message can finish before an
  earlier one. A failed message also keeps its place only with in-memory retry, because a delayed
  retry reorders (see *Retries* below).
- **No scale-out for that queue.** Only one consumer works at a time, so adding instances buys
  failover, not throughput. `ChannelCount` adds none either: the broker keeps one consumer of the
  queue active across every channel and every instance, and the others stand by. To scale a partitioned workload across instances, shard into multiple
  queues (one per partition) and bind each instance to its own — a larger change that is out of
  scope here. This mirrors MassTransit, whose in-process partitioner is likewise single-instance.
- **Existing queues.** The single-active-consumer flag is a queue argument fixed at declaration.
  When it is enabled on a queue that already exists, the broker refuses the declare with
  `406 PRECONDITION_FAILED`, and the bus does not start. Delete the queue (its messages go with
  it), or turn on `RecreateChangedQueues` so the bus re-creates the queue and keeps its messages
  (see [Re-creating Changed Queues](#re-creating-changed-queues)). Until the re-create, the bus
  consumes the queue as it is and logs error 1519: every instance gets deliveries, so the order
  across instances does not hold.
- **At-least-once on failover.** When the active consumer dies mid-delivery, unacknowledged
  messages are redelivered to the promoted consumer, so a handler may observe a message more than
  once. Make handlers idempotent; broker-level exactly-once delivery is not provided.
- **Rolling deploys.** A stopping instance hands the queue over only when it closes its channel,
  after its deliveries in progress are done, so the next instance continues in order. See
  *Stopping Consumers* below.

## Stopping Consumers

The consumer host stops the consumers when the application stops (for example in a rolling
deploy) and when test infrastructure such as `Vulthil.xUnit` pauses them around a reset. All
consumers of the bus stop at the same time:

1. A consumer starts no new delivery. A delivery that arrives after this point does not run:
   on a normal queue it is requeued, so another instance takes it at once; on a single active
   consumer queue (every partitioned queue is one) it stays unsettled, and the channel close
   returns it to its place in the queue.
2. On a normal queue the consumer is canceled, so the broker sends it no more deliveries. On a
   single active consumer queue it is **not** canceled: a cancel makes the broker activate the
   next instance at once, while this one still holds unsettled deliveries, and the next instance
   could then process a later message before an earlier one.
3. The deliveries in progress finish and are acknowledged on the open channel. An in-memory retry
   that waits for its back-off ends at once instead, and its delivery stays unsettled. On a
   partitioned queue, a delivery that waits on its lane does not start.
4. The channel closes. The broker returns every unsettled delivery to its original place in the
   queue, and only then activates the next consumer of a single active consumer queue, which gets
   the messages in order.

Step 3 waits until the caller that stops the host gives up. At application shutdown that is the
host's `HostOptions.ShutdownTimeout`: 30 seconds by default, shared by all hosted services. Raise
it when your handlers can take longer:

```csharp
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

A [graceful shutdown](packages/vulthil-sharedkernel-api.md#graceful-shutdown) waits before the consumers stop,
and that wait is part of the same timeout.

At that deadline the handlers that still run are canceled through their `CancellationToken`, and
the stop returns without waiting for them; each channel closes after its last handler. Their
messages stay unsettled and are delivered again. The same holds for a failed message that waits for
the broker to confirm its [retry copy](#when-the-broker-does-not-store-the-retry-copy). A handler
that ignores the cancellation can still run when the host closes the connection; the next instance
then gets its message again, and the later ones, while it still runs, so on a single active consumer
queue the order no longer holds. A crash or a lost connection also delivers unsettled messages again,
so make handlers idempotent (see *Idempotent receivers (inbox)*).

### When the broker cancels a consumer

The broker cancels a consumer on its own when its queue is deleted, for example by hand in the
management UI. The RabbitMQ bus then declares the queue again, with its exchange, bindings, retry
queue and dead-letter queue, and consumes it again on the same channel with the same consumer tag.
It waits 1 second first: the broker cancels the consumer before the delete is done, and a bind or a
consume on a queue that it still deletes can make it close the whole connection. A declare that
fails is tried again, and the wait doubles up to 30 seconds, until the declare succeeds or the
consumers stop. The deliveries in progress still finish.

When the connection itself is lost, the client recovers it also while the queue does not exist, and
the bus then declares and consumes the queue again.

A delete removes the messages in the queue, and a message that is published while the queue does
not exist reaches no queue. Both are lost.

### When the broker closes a consumer channel

When one operation on a channel fails, the broker closes that channel, and the connection stays up.
For a consumer channel, this happens for example when:

- A consumer fails for good and the [fault exchange](#faults) was deleted. The bus publishes a fault
  on the consumer channel.
- A handler runs longer than the broker's `consumer_timeout`. RabbitMQ 4.2 then closes the channel.
  RabbitMQ 4.4 cancels the consumer of a quorum queue instead.
- The queue is deleted again before the bus consumes it again after a cancel.

The closed channel consumes nothing, and its unacknowledged messages go back to the queue. Only the
RabbitMQ client opens a closed channel again, after a connection recovery. While the connection stays
up, no recovery comes. So the bus logs error 1114 with the broker's reason, and the bus health check
reports `Unhealthy` until the channel is open again (see [Health Checks](#health-checks)). Restart the
process when the channel does not consume again. Also remove the cause, because the message that
closed the channel comes back and can close the next one.

A lost connection closes every channel too, but the bus does not report that: the client recovers the
connection with its channels and consumers.

## Retries

Retry policies are resolved **per consumer**. A consumer's effective policy is its own
`AddConsumer<TConsumer>(c => c.UseRetry(...))` when configured, otherwise the queue-level
`q.UseRetry(...)` default; a consumer with neither fails terminally on its first failure. The
resolution also applies to polymorphic registrations — a policy configured on
`IConsumer<IOrderEvent>` governs deliveries of every subscribed concrete implementer.

Request consumers never retry: a thrown exception is immediately returned to the requester as an
RPC fault reply (see [Request/Reply](#requestreply)), so `AddRequestConsumer<TConsumer>()` takes no
retry policy, and a queue-level default does not apply to them. Retry a failed request on the
requesting side if needed.

There are two execution modes:

- **Delayed re-delivery (default):** a failed message is re-published to the queue's retry
  exchange with a delay and re-delivered later. Good for back-off without holding a consumer,
  but it **reorders** relative to other messages. `r.Immediate(n)` without `r.InMemory()` also
  uses this mode: each attempt goes through the broker, only with no delay.
- **In-memory:** the consumer is re-invoked in-process while the delivery is held, preserving
  order. Opt in with `q.UseRetry(r => r.Immediate(3).InMemory())`. Partitioned queues
  use in-memory retry **automatically**, since ordering requires it.

The RabbitMQ transport declares the `{queue}.Retry` exchange and queue only when the queue can use
them: the queue is not partitioned, and at least one one-way consumer has a delayed re-delivery policy.

### When the broker does not store the retry copy

For a delayed re-delivery, the consumer publishes a copy of the message to the retry queue. It
acknowledges the message only after the broker confirmed that copy, so the message is always in one
of the two queues. When the connection is lost or the application stops between the two steps, the
message can arrive twice, so make handlers idempotent (see *Idempotent receivers (inbox)*).

The broker does not store the copy when, for example, the retry queue or its exchange was deleted, or
the retry queue has a length limit and refuses new messages. The message then takes another way:

| The queue has | What happens to the message | Error |
|---|---|---|
| A dead-letter queue | It goes to the dead-letter queue at once, before its retries are used up. A consumer that still had retries left publishes no fault. | 1116 |
| No dead-letter queue | It is retried in this process, as with in-memory retry: the same delays, the same number of retries, and only the consumers that failed. It holds a consumer slot until then. | 1117 |

Both errors carry the broker's reason. The bus declares the retry queue and its exchange when it
starts, so a restart brings back what was deleted. You can then
[send the dead-lettered messages again](#replaying-dead-lettered-messages).

The copy has no AMQP `user-id`, also when the message had one: the broker refuses the `user-id` of a
user that is not the user of the connection.

The copies use the publisher's channels, so they count toward
[`PublishChannelPoolSize`](packages/vulthil-messaging-rabbitmq.md#transport-options).

### Several consumers on one delivery

When a queue runs several consumers for the same message, one consumer's failure neither skips
the others in that attempt nor re-runs the ones that already succeeded:

- Every pending consumer runs once per attempt; failures are collected per consumer.
- Every attempt of every consumer runs in its own DI scope, so one consumer's scoped state (for
  example an unsaved `DbContext`) never reaches another consumer, and a retried attempt starts clean.
- On retry, **only the consumers that failed are re-dispatched** — on the delayed path the
  re-publish stamps the failed consumers' identities into an `x-retry-handlers` header and the
  re-delivery dispatches just those (an identity that no longer matches — the consumer was renamed
  or removed mid-retry — is logged and skipped).
- Retries advance in shared rounds counted by `x-retry-count`, and each consumer's budget and
  back-off come from **its own** policy. Consumers retrying in the same round share the actual
  wait: the longest delay any of their policies requests, so no consumer retries earlier than its
  own back-off asks (it may retry later).
- The delivery is held in-process (in-memory mode) when the queue is partitioned or any retrying
  consumer's policy is in-memory; otherwise it goes through the retry queue.
- A consumer that exhausts its retries (or has no policy, or threw an ignored exception) fails
  terminally: its `Fault<T>` is published immediately, while the delivery stays live for any
  consumers still retrying.

`UseDeadLetterQueue()` names the dead-letter exchange and the dead-letter queue `{queue}.Error`.
Pass `queueName` and `exchangeName` to give them other names.

On exhaustion the message is dead-lettered (when a dead-letter queue is configured) in both
modes — precisely, the delivery is nacked for dead-lettering when its **final** retry round ends
with a terminal failure. A consumer that failed terminally in an earlier round (while others kept
retrying and eventually succeeded) is reported through its published fault, not through the
dead-letter queue. After you fix the cause, you can
[send the dead-lettered messages again](#replaying-dead-lettered-messages).

When a consumer still runs at the shutdown deadline (see [Stopping Consumers](#stopping-consumers))
or when its channel closes, its `CancellationToken` is canceled. When the consumer stops on it, the
delivery is left unsettled so the broker delivers it again: no fault is published for that attempt, and
a request consumer sends no reply. A consumer's own `OperationCanceledException` before that is an
ordinary failure, so the retry policy applies.

The worker writes `x-retry-count` as a number. A delivery can also carry it as text — the RabbitMQ
management UI, for example, sends header values as strings by default — and the text counts when it
is a whole number. Any other value counts as round 0, so the consumers run as on a first delivery.

### Ignored exceptions

`r.Ignore<TException>()` (or the `IgnoreExceptions` list in configuration) exempts exception
types from retrying — a matching failure is immediately terminal. Only the exact type matches: an
exception that derives from an ignored type is retried, so list each type. The ignore list is resolved
once, on first use; config-supplied names outside the core library must be **assembly-qualified**
(`"Acme.Orders.PricingException, Acme.Orders"`), and a name that cannot be resolved is skipped
with a startup warning — the exceptions it was meant to exclude are retried.

> **Head-of-line caveat (delayed re-delivery):** the delayed retry uses one shared retry queue with a
> per-message TTL, and RabbitMQ expires messages only from the *head* of a queue. With variable or jittered
> back-off intervals, a long-delay message at the head holds back shorter-delayed messages queued behind it.
> For predictable timing, use a single fixed interval (uniform TTL) or in-memory retry (`r.InMemory()`), which
> holds the delivery in-process and is unaffected.

## Faults

When a consumer fails terminally — its retries exhausted, or it has no retry policy — a `Fault<T>`
is published **by convention** to a shared topic exchange (default `Fault.Exchange`, configurable via
`Messaging:Options:FaultExchangeName`). Faults are per consumer: one fault is published for each
terminally-failed consumer, so a delivery dispatched to several consumers can produce several faults,
each carrying that consumer's exception. No per-message opt-in by the producer is required, so faults
are observable broker-side without changing any producer. The faulted message's URN is the routing
key, so an operator binds a queue to the fault exchange — `#` for every fault, or a specific URN to
filter by faulted message type — and reads the payload. The fault body is a `Fault<T>` JSON document
(the AMQP `type` is `Fault<{original-urn}>`):

```csharp
public sealed record Fault<TMessage> where TMessage : notnull
{
    public required TMessage Message { get; init; }            // the original message body
    public required string ExceptionMessage { get; init; }
    public required string? StackTrace { get; init; }
    public required string ExceptionType { get; init; }
    public required DateTimeOffset FaultedAt { get; init; }
    public required MessageContextSnapshot OriginalContext { get; init; } // original transport metadata
}
```

`Message` is the faulted message's own payload — for envelope-wrapped (Vulthil-produced) deliveries
the wire envelope is unwrapped before the fault is built — so a subscriber reads the original fields
with a plain deserialization. `OriginalContext` is the context of the attempt that failed for good, so
its `RetryCount` is the round the consumer failed on:

```csharp
var fault = JsonSerializer.Deserialize<Fault<OrderCreatedEvent>>(body, jsonOptions)!;
var orderId = fault.Message.OrderId;
```

The fault exchange is a diagnostics/observability broadcast — drain it with a monitoring service or
any AMQP consumer bound to the exchange — rather than a typed `IConsumer<Fault<T>>` endpoint.

A message can override the routing per-message: if it carries an explicit `FaultAddress`, the fault is
routed **point-to-point** to that address (through the broker's default exchange) instead of being
broadcast to the fault exchange — exactly one fault per terminally-failed consumer is emitted either
way. The address is the one the consumer sees as `IMessageContext.FaultAddress`: the envelope's
`faultAddress` for a Vulthil message, the `FaultAddress` header for a bare-JSON message. Set it on
publish:

```csharp
await publisher.PublishAsync(new OrderCreatedEvent(orderId), ctx =>
{
    ctx.SetFaultAddress(new Uri("queue:order-faults"));
    return ValueTask.CompletedTask;
});
```

Fault publishing is best-effort: a failure to publish the fault is logged and never prevents the
original delivery from being settled (nacked for dead-lettering). A deleted fault exchange is
different: the broker then [closes the consumer channel](#when-the-broker-closes-a-consumer-channel),
and the message goes back to the queue. The bus declares the fault exchange when it starts.

### Poison deliveries

Deliveries that fail **before** a consumer can run bypass the retry and fault machinery entirely, and
no `Fault<T>` is published for them:

- **Unknown message type** (no consumer/plan matches the delivery's type identity): the delivery is
  **nacked without requeue**, with a warning log. When the queue has a dead-letter queue configured
  (`q.UseDeadLetterQueue()`), the broker moves it there; otherwise it is discarded. The dead-letter
  queue then keeps the messages an instance does not know yet: in a rolling deploy that adds a
  subscription or a command, the old instances still consume the queue and get a share of the new
  messages, and a message class renamed on the consumer side without `m.Urn` stops matching the URN
  its producers send. A subscription removed from the code leaves its binding on the broker, so its
  messages keep arriving, take this path, and collect in the dead-letter queue. Turn on
  [`RemoveStaleBindings`](#removing-stale-bindings) to remove such bindings.
- **Undeserializable body** (malformed JSON, a body that deserializes to `null`, or a constructor or a
  JSON converter of the message that throws): the delivery is **nacked without requeue**, with an error
  log that has the exception. When the queue has a dead-letter queue configured
  (`q.UseDeadLetterQueue()`), the broker moves it there; otherwise it is discarded. A constructor that
  checks its arguments therefore dead-letters each message that breaks the rule, also a message that was
  valid when an older version sent it.
- **Unreadable metadata** (a header or an envelope field the worker cannot parse, such as an address
  that is not a valid URI): the delivery is **nacked without requeue**, with an error log, like an
  undeserializable body. Any other failure outside the consumers that would leave the delivery
  unsettled is handled the same way, except a
  [retry copy that the broker does not store](#when-the-broker-does-not-store-the-retry-copy). During
  shutdown the delivery is left unsettled instead, so the broker delivers it again.

## Replaying Dead-lettered Messages

A dead-letter queue keeps the messages that the queue could not process. After you fix the cause,
`IDeadLetterReplayer` sends them to the queue again. The transport registers it. The library adds no
endpoint, so call it from your own admin endpoint or job:

```csharp
app.MapPost("/admin/queues/{queue}/replay", async (string queue, IDeadLetterReplayer replayer, CancellationToken ct) =>
{
    var replayed = await replayer.ReplayAsync(queue, maximum: 100, ct);
    return TypedResults.Ok(replayed);
}).RequireAuthorization("admin");
```

Give the name of the queue, not the name of its dead-letter queue. The application that makes the call
must be the one that configures the queue: an unknown name throws an `ArgumentException`, and a queue
without `UseDeadLetterQueue()` throws an `InvalidOperationException`. The call returns the number of
messages that it sent again. Without `maximum` it sends all of them.

A replayed message is a new delivery of the same message. It keeps its message ID, its correlation ID,
its own headers, its type, and its routing key. It loses its retry count, so each consumer gets its full
retry budget again. It also loses the broker's `x-death` header, and a time to live or a
[delivery time](#delayed-messages) that the publisher set.

What to know:

- **Every consumer of the queue runs again**, also a consumer that completed the message before. Turn on
  the [inbox](inbox-pattern.md) to skip the consumers that completed it. The inbox knows them only until
  its retention sweep deletes their markers, so keep the markers longer than a message waits in the
  dead-letter queue.
- **A message can fail again.** It then goes back to the dead-letter queue, and the next call sends it
  again. One call handles at most the messages that are there when it starts, so it always ends. A
  message with an unknown type comes back until you deploy a version that knows the type.
- **No message is lost, but one can be sent twice.** A message leaves the dead-letter queue only after
  the broker confirmed the new copy. If the application stops between the two steps, the message is in
  both queues.
- **The order changes.** The message goes to the end of the queue, after newer messages. This is also
  so for a [partitioned queue](#ordered-processing-per-aggregate).
- **A shared dead-letter queue works, but its own queue is better.** When several queues use one
  dead-letter queue (`UseDeadLetterQueue("shared.Error")`), the call sends only the messages of the
  queue that you name and leaves the others there. It must read the others to find them, so it takes
  longer, their order can change, and a call for another queue at the same time can miss them. Call
  again to get those.
- **Some messages stay.** A message without an `x-death` header did not come from a queue, for example
  because someone put it there by hand. The call cannot know its queue, so it leaves the message there.
- **A call does not see a message that still waits for its [delivery time](#delayed-messages).** This happens
  only when the message came to the dead-letter queue before that time, for example because a classic queue
  delivered it at once and a consumer failed. The broker holds it in the dead-letter queue until that time.

The call logs event id 1600 with the number of messages. The transactional outbox has its own dead
letters, which are rows in the database: see
[Replaying dead-lettered messages](outbox-pattern.md#replaying-dead-lettered-messages) in the outbox
article.

## Routing Keys

Routing keys flow through two distinct configuration sites, one on each side of the wire:

- **Producer side** — `MessageConfiguration<TMessage>.UseRoutingKey(selector)` controls the key the
  publisher writes onto each outgoing message. `context.SetRoutingKey(...)` in the `configure` callback of a
  publish overrides it for that message.
- **Consumer side** — `q.Subscribe<TMessage>(routingKey)` controls the binding pattern the broker
  uses to filter deliveries for the queue.

The two sites can use the same value (typical for direct exchanges) or different values (e.g. a topic
binding `order.*` matching producer keys like `order.created`). When the binding pattern is left null,
the broker receives an empty pattern: fanout/headers exchanges ignore it; direct/topic exchanges only
match an empty published key — supply a specific pattern explicitly when needed. An explicit pattern
replaces the consumer's auto subscription for that message type (see
[Subscriptions and Polymorphism](#subscriptions-and-polymorphism)).

Exchange-type choice belongs to the **message** exchange (`MessageConfiguration<TMessage>.ExchangeType`),
which is where `Subscribe` binding patterns filter. The queue's **own** exchange
(`QueueDefinition.ExchangeType`) must stay `Fanout`: the queue is bound to it with an empty routing key,
and retry re-deliveries dead-letter back into it carrying the original routing key, so a Direct, Topic,
or Headers queue exchange would silently drop both normal and retry deliveries. The RabbitMQ transport
rejects a non-fanout queue exchange when the host starts.

The same startup check rejects `Exclusive = true` on a quorum queue (`IsQuorum` is `true` by default),
because RabbitMQ cannot declare an exclusive quorum queue. Set `IsQuorum = false` for an exclusive
classic queue.

```csharp
// Producer side: what the publisher writes on the wire.
messaging.ConfigureMessage<OrderCreatedEvent>(message =>
{
    message.ExchangeType = MessagingExchangeType.Topic; // a fanout exchange, the default, ignores the pattern
    message.UseRoutingKey(e => $"order.{e.Region}");
    message.UseCorrelationId(e => e.OrderId.ToString());
});

// Consumer side: how the queue binds. Pattern matches the producer's published key.
messaging.ConfigureQueue("order-projector", q =>
{
    q.Subscribe<OrderCreatedEvent>("order.*");
    q.AddConsumer<OrderProjector>();
});
```

The producer and the consumer both declare the message exchange. When they are two services, give the message the same
exchange settings in both.

## Message Configuration

Each message type is associated with a `MessageConfiguration` that controls the
exchange name, exchange type, durability, routing/correlation formatters used
when publishing, and the stable wire URN. The `Exchange` defaults to the message
CLR full type name when constructed via `MessageConfiguration<TMessage>`; the
publisher and bus topology share that same source of truth, so they never get
out of sync.

```csharp
messaging.ConfigureMessage<OrderCreatedEvent>(m =>
{
    m.Exchange = "orders.events";            // override default of typeof().FullName
    m.ExchangeType = MessagingExchangeType.Topic;
    m.Durable = true;
    m.UseRoutingKey(e => $"order.{e.Region}");
});
```

### Wire identity (URN)

Every message type carries a stable wire URN that identifies it on the broker
independent of its CLR type name. The default is derived from the CLR type:

```
urn:message:Acme.Orders:OrderCreatedEvent
```

Override it via `MessageConfiguration<T>.Urn` to keep the wire identity stable
across CLR renames — producers and consumers on different versions agree on the
URN even if their C# class names diverge:

```csharp
messaging.ConfigureMessage<OrderCreatedEvent>(m =>
{
    m.Urn = new Uri("urn:message:Acme.Orders:OrderPlaced");
});
```

The URN is the dispatch key on the receive side — it appears in the message
envelope's `messageType` field, and `MessageExecutionRegistry<THandler>` keys its
execution plans by URN.

### Configuring a base type

`ConfigureMessage<TBase>` on a base class also sets the defaults of every derived
message type that has no configuration of its own: the exchange type, `Durable`,
`AutoDelete`, `Arguments`, and the routing-key and correlation-id selectors. A
derived type keeps its own identity: its exchange and its URN come from its own
type name, so a receiver can tell sibling types apart, and a queue binds to each
concrete type's own exchange. An `Exchange` or `Urn` set on the base applies to
the base type itself only. The nearest configured base wins, and a derived type's
own `ConfigureMessage` call replaces the inherited settings.

Call `ConfigureMessage<TBase>` before the `ConfigureQueue` calls that use the derived
types. `ConfigureQueue` fixes the settings of the types that its queue consumes, so a
later call for the base type does not change them.

```csharp
messaging.ConfigureMessage<OrderEvent>(m =>
{
    m.ExchangeType = MessagingExchangeType.Topic;
    m.UseRoutingKey(e => $"order.{e.Region}");
});
// OrderPlaced : OrderEvent publishes to its own topic exchange, Acme.Orders.OrderPlaced,
// as urn:message:Acme.Orders:OrderPlaced, with the order.{Region} routing key.
```

### Message envelope (wire format)

Vulthil-produced messages are wrapped in a JSON envelope with explicit metadata
fields rather than relying on AMQP `BasicProperties` headers:

```json
{
  "messageId":      "01931d7e-...",
  "correlationId":  "a3f1...",
  "conversationId": "a3f1...",
  "initiatorId":    "01931d7d-...",
  "messageType":    "urn:message:Acme.Orders:OrderPlaced",
  "message":        { "OrderId": "abc", "Amount": 100 },
  "sentTime":       "2026-05-27T12:00:00Z",
  "headers":        { "tenant": "acme" }
}
```

`BasicProperties.MessageId`, `CorrelationId`, and `Type` (= URN) are still
mirrored into AMQP for broker tooling and trace propagation, but the envelope
is the source of truth. On a request, the AMQP `CorrelationId` is the request id
instead (see [Reply wire format & correlation](#reply-wire-format--correlation)).

The payload in `message` uses the property names of the C# type, and the receiver
matches them case-sensitively. To use other JSON settings, for example camelCase
names, set the same options in every service that sends or receives the messages:

```csharp
messaging.ConfigureMessagingOptions(options =>
    options.JsonSerializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web));
```

Every message the transport creates — publishes, sends, requests, RPC replies
and faults — also carries `ContentType` (`application/json`) and a
`Timestamp`. A reply carries its envelope's `MessageId` and the request's AMQP
`CorrelationId`; a fault carries a `MessageId` of its own and the faulted
delivery's `CorrelationId`. Publishes and sends are persistent; requests,
replies and faults are not. A retry re-publish keeps the properties of the
delivery it re-publishes.

External producers that emit bare JSON (no envelope) are accepted on the
receive path — the worker probes the body and falls back to using
`BasicProperties.Type` as the type identity: the URN or the full name of the C#
type. Without a `Type`, it uses the name of the exchange. A body is an envelope
when it has a `message` and a `messageType` that is an absolute URI. The worker
does not read an envelope with another invalid field as bare JSON; it
[rejects the delivery](#poison-deliveries).

## Subscriptions and Polymorphism

Topology and dispatch are separated:

- **Subscriptions** = exchange bindings. A queue is subscribed to a concrete
  message type via `q.Subscribe<TConcrete>()`; at topology setup time, the
  queue's binding to `TConcrete`'s exchange is declared.
- **Consumers** = handlers. A consumer is registered via
  `q.AddConsumer<TConsumer>()` where `TConsumer` implements
  `IConsumer<TMessage>` — `TMessage` may be a concrete type, an interface, or
  an abstract base.

When `TMessage` is **concrete**, the consumer's message type is auto-subscribed
at build time with a null routing key, so the simple case needs no `Subscribe`
call:

```csharp
m.ConfigureQueue("orders", q => q.AddConsumer<OrderCreatedConsumer>());
// → q is auto-subscribed to OrderCreatedEvent.
```

An explicit `q.Subscribe<TConcrete>(routingKey)` replaces the auto subscription
for that type, so the queue binds only with the patterns it asks for. Call
`Subscribe` once for each pattern when the queue needs more than one. When the
queue already exists on the broker with the auto subscription, its empty-key
binding stays there until [`RemoveStaleBindings`](#removing-stale-bindings)
removes it.

When `TMessage` is **polymorphic** (an interface or abstract base), the
consumer fires for any concrete delivery whose CLR type is assignable to it —
but the queue must explicitly subscribe to the concrete types it wants to bind:

```csharp
// OrderProjector : IConsumer<IOrderEvent>
m.ConfigureQueue("order-projector", q =>
{
    q.Subscribe<OrderPlaced>();      // bind queue to OrderPlaced exchange
    q.Subscribe<OrderCancelled>();   // bind queue to OrderCancelled exchange
    q.AddConsumer<OrderProjector>(); // fires on either delivery
});
```

`SubscribeAll<TInterface>(Assembly)` discovers concrete implementers in the
supplied assembly and calls `Subscribe<TConcrete>` for each — abstract types
and interfaces are skipped (only concrete types have exchanges):

```csharp
m.ConfigureQueue("order-projector", q =>
{
    q.SubscribeAll<IOrderEvent>(typeof(OrderPlaced).Assembly);
    q.AddConsumer<OrderProjector>();
});
```

Dispatch is transitive: with a hierarchy `OrderPlaced : IOrder : IOrderEvent`,
a single `OrderPlaced` delivery fires consumers registered against the concrete
`OrderPlaced`, against `IOrder` (immediate interface), and against
`IOrderEvent` (transitive interface).

A producer may hold the message as a base type or an interface, for example
`foreach (IOrderEvent orderEvent in events) await publisher.PublishAsync(orderEvent);`.
The message still goes to its concrete type's exchange, and its body carries
every member of the concrete type, on a direct publish or send and through the
outbox alike.

### Validation at composition time

At the end of each `ConfigureQueue` call, a build pass validates the queue's wiring
and throws with a descriptive message if anything is incoherent:

- A consumer with no matching concrete subscription (e.g. `IConsumer<IOrderEvent>`
  but no `Subscribe<TConcrete>` for any implementer).
- A subscription with no matching consumer.
- A request consumer registered against an abstract or interface request type
  (responses are typed and can't depend on the concrete request type).

These failures surface at app startup, not at the first message delivery.

### Request consumers stay non-polymorphic

`IRequestConsumer<TRequest, TResponse>` requires a concrete `TRequest` — the
response type is fixed and can't be selected by the incoming concrete type.
A request type has at most one request consumer in the whole application,
because a request needs exactly one reply. A different consumer of the same
request type, or the same consumer on a second queue, fails fast at
composition; the same consumer registered again on the same queue counts once.

`MessageConfiguration` instances can also come from configuration — see below.

## Removing Stale Bindings

RabbitMQ keeps a binding until something removes it. When you remove a consumer
or a subscription from a queue, the binding from the message exchange stays, so
the queue still receives that message type. No consumer on the queue handles it,
so the bus rejects those deliveries (see [Poison deliveries](#poison-deliveries)):
they collect in the queue's dead-letter queue when it has one, and are discarded
otherwise.

Turn on `RemoveStaleBindings`, and the RabbitMQ transport removes those bindings
itself. There is no unbind call to write, or to remember to keep until every
environment has run it:

```csharp
builder.AddMessaging(m =>
{
    m.UseRabbitMq(configureTransport: options => options.RemoveStaleBindings = true);
    m.ConfigureQueue("order-events", q => q.AddConsumer<OrderCreatedConsumer>());
});
```

```json
{ "Messaging": { "RabbitMq": { "RemoveStaleBindings": true } } }
```

| Option | Default | |
|---|---|---|
| `RemoveStaleBindings` | `false` | Turns the check on. |
| `ManagementUri` | `null` | The address of the management HTTP API. |
| `TopologyCheckInterval` | 1 minute | The time between two checks of a queue. The first check runs one interval after the bus starts. It must be more than zero and at most 49 days. |

AMQP cannot list bindings, so the bus reads them through the RabbitMQ management
HTTP API:

- The broker needs the management plugin (`rabbitmq_management`, which the
  `rabbitmq:*-management` images turn on). LavinMQ serves the same API.
- The bus logs in to the API with the AMQP user name and password, in the
  virtual host of the AMQP connection. The user needs the `management` tag on
  top of its rights on the virtual host.
- The API address is the AMQP host on port 15672, or on port 15671 when the AMQP
  connection uses TLS. Set `ManagementUri` when the API is somewhere else, such as
  a container whose management port maps to a random host port, or a hosted
  broker that serves the API on port 443. A user name and password in
  `ManagementUri` replace the AMQP login for the API.

In an Aspire AppHost, `WithManagementPlugin()` maps the management port to a
random host port, so give the service the management endpoint:

```csharp
var rabbitMq = builder.AddRabbitMQ("rabbitMq")
    .WithManagementPlugin();

builder.AddProject<Projects.Orders>("orders")
    .WithReference(rabbitMq)
    .WithEnvironment("Messaging__RabbitMq__ManagementUri", rabbitMq.Resource.ManagementEndpoint);
```

### What the check removes

For each queue it consumes, the bus declares these bindings:

- the queue's own exchange (the exchange with the queue's name) to the queue;
- for each subscription, the message exchange to the queue's own exchange, with
  the subscription's routing key.

The check removes every other binding into the queue or into the queue's own
exchange. That includes a binding that someone added by hand or with another
tool, and every binding with arguments, because the bus declares none. It never
removes the default exchange's binding, never deletes a queue or an exchange, and
never touches the retry and dead-letter topology or a queue that the bus does not
consume. Each check also declares the queue's bindings again first, so a binding
that went missing comes back.

### Rolling deploys

During a rolling deploy, the old and the new version consume the same queue,
and each one would see the other's bindings as stale. So every consumer tag of
the bus carries a fingerprint of the queue's bindings and of the settings of the
queue and its own exchange (`vulthil.{fingerprint}.{id}`), and the bus removes
bindings from a queue only when:

- every consumer of the queue has the same fingerprint as this process;
- the management API lists one of this process's own consumers, and at least as
  many consumers as the broker counts live over AMQP, because the API shows
  consumers a few seconds late.

The old bindings go at the first check after the last consumer of the old
version leaves. A consumer from an older version of this library, from another
library, or with a tag that the broker made, blocks the removal while it
consumes the queue. A check that fails logs a warning and runs again after the
next interval; it never stops the bus. When the broker does not collect consumer
details (management statistics are off), the bus logs a warning once per queue
and removes nothing.

### Changing a message's exchange type

RabbitMQ cannot change the type of an exchange: a declare with another type fails
with `PRECONDITION_FAILED`, and the bus logs an error (see
[When the broker refuses a declare](#when-the-broker-refuses-a-declare)). To move
a message to another exchange type, give it a new exchange name with the new
type:

```csharp
m.ConfigureMessage<OrderCreatedEvent>(message =>
{
    message.Exchange = "orders.created.v2";
    message.ExchangeType = MessagingExchangeType.Topic;
});
```

The queues bind to the new exchange, and the check removes the bindings from the
old one after the last old consumer leaves. A publisher that still runs the old
version publishes to the old exchange, so bind the old exchange to the new one
until every publisher runs the new version. The check does not touch that
binding, because its destination is not a queue's own exchange, and RabbitMQ
delivers a message to a queue only once, even when two routes lead to it.

## Re-creating Changed Queues

RabbitMQ cannot change the settings of a queue or an exchange. When the code
declares a queue with other settings than the broker has, the broker refuses the
declare with `PRECONDITION_FAILED`, and the bus does not start. Examples are a
classic queue that the code now declares as a quorum queue, a queue that turns on
single active consumer or a dead-letter queue, or a queue exchange that another
library made with another type. The bus then logs an error that quotes the
broker's reason and says how to fix it (see
[When the broker refuses a declare](#when-the-broker-refuses-a-declare)), and it
tries to start again after a delay.

Turn on `RecreateChangedQueues`, and the RabbitMQ transport re-creates the queue
or its exchange itself:

```csharp
builder.AddMessaging(m =>
{
    m.UseRabbitMq(configureTransport: options => options.RecreateChangedQueues = true);
    m.ConfigureQueue("order-events", q => q.AddConsumer<OrderCreatedConsumer>());
});
```

```json
{ "Messaging": { "RabbitMq": { "RecreateChangedQueues": true } } }
```

It uses the same management HTTP API, `ManagementUri` and `TopologyCheckInterval`
as `RemoveStaleBindings` (see [Removing Stale Bindings](#removing-stale-bindings)),
and you can turn on either one or both. Without a management API address, the
bus refuses the changed declare as it does when the option is off.

### How the re-create works

1. At start, the bus consumes a changed queue as it is, through an exchange that
   is used as it is, and logs a warning.
2. At each check, it re-creates the queue only when every consumer of the queue
   runs the same settings as this process (the same rule as in
   [Rolling deploys](#rolling-deploys)), so an old version that still consumes
   the queue holds the re-create back.
3. An exclusive lock queue, `{queue}.Recreate.Lock`, lets one process do the
   re-create at a time.
4. A holding queue, `{queue}.Recreate`, receives the messages that are
   published while the queue or its exchange is gone.
5. When the queue differs, the bus drains it: new messages go to the holding
   queue, and the bus waits until the queue is idle: it holds no message, and its
   consumers handle none. The exchange is re-created only when the retry queue
   holds no message.
6. The bus deletes the queue or the exchange and declares it with the new
   settings. The consumers start to consume the new queue again by themselves
   (see [When the broker cancels a consumer](#when-the-broker-cancels-a-consumer)).
7. The bus moves the held messages into the queue and deletes the holding queue.

The drain lets the bus re-create a busy queue too. New messages wait in the
holding queue during the drain, so they arrive later: the bus waits at most one
minute (event 1520 tells that a drain starts). When the queue does not become
idle in that time, the bus moves the held messages into the old queue, logs
warning 1521, and keeps the old settings. Then no process drains the queue
until a back-off ends: 5 minutes, and twice as long after each further drain
that does not end in time, up to one hour. Until then a process re-creates the
queue only at a check that finds it idle. A queue named
`{queue}.Recreate.Backoff` holds the back-off on the broker, so every instance
sees it, also after a restart. The broker deletes it one hour after the back-off
ends, and the bus deletes it after the re-create. Delete it by hand to let the
next check drain again at once.
A message that is sent straight to the queue (point-to-point) keeps arriving
in it during the drain, so a queue with a steady stream of such messages can
stay busy.

When a process stops during a re-create, the holding queue stays. A stop never
leaves the queue or its exchange deleted: the bus finishes the delete and the
declare first. A stop or an error during the drain, such as a management API
that fails, routes new messages to the queue again before the run ends.
The next check of any process that runs a check (with `RemoveStaleBindings` or
`RecreateChangedQueues` on) moves the held messages into the queue and deletes the
holding queue, also when that process does not re-create. When every process
turns both options off, the holding queue stays: move its messages into the queue
by hand and delete it, or turn one of the options on again.

### What to know

- A message can arrive twice, because some messages reach both the queue and the
  holding queue. Make handlers idempotent
  (see *Idempotent receivers (inbox)*).
- When the run re-creates the queue or its exchange, the bus moves the held
  messages into the queue while the holding queue still takes the new ones, and
  only then routes new messages to the queue again, so the held messages stay
  ahead of them. Until then the queue gets new messages only as fast as the bus
  moves them, so this part of the move stops after 10 seconds. The messages that
  are still held then are moved after the route swap, behind the newer messages
  that reach the queue straight, so their order can change. When messages arrive
  faster than the bus moves them, or the move takes longer than 10 seconds, that
  part is bigger.
- When the run only finishes a holding queue that an earlier run left, the queue
  kept its route, so the bus routes new messages to the queue again first and
  then moves the held messages behind them.
- A message that is sent straight to the queue (point-to-point) during the
  re-create arrives in the queue ahead of the held messages that were published
  before it.
- A message that is sent straight to the queue (point-to-point) at the moment the
  queue is gone reaches no queue, and the sender gets an error.
- The management API counts the messages in work some seconds late, so the bus
  waits 6 seconds before the delete and checks again. A message that a consumer
  takes in that time and then rejects cannot go to the dead-letter queue. Its
  fault message is still published.
- The bus never re-creates an exclusive queue, a retry queue, or a dead-letter
  queue.
- A message that waits for its delivery time (see [Delayed Messages](#delayed-messages))
  cannot be moved, and a delete would lose it. The bus does not drain or
  re-create a queue that holds one until the broker delivers it, so a queue that
  always holds such messages keeps its old settings. One that is published
  during a re-create waits in the holding queue. That queue then stays, and each
  check moves the messages that are due, so they can arrive one
  `TopologyCheckInterval` late.
- The management API counts these messages some seconds late too. A message with
  a delivery time that is sent straight to the queue (point-to-point) in the last
  seconds before the delete can be lost.
- Until the re-create, the queue keeps its old settings. A queue that the code
  now declares with a single active consumer (every partitioned queue is one)
  has none on the broker, so every instance gets deliveries and the order across
  instances does not hold. The bus logs error 1519 for such a queue at start. The
  drain lets a check re-create it soon, also while it is busy. To keep the
  order until then, run one instance.

### When the broker refuses a declare

The bus logs an error for each declare that the broker refuses because the queue
or exchange exists with other settings. The error quotes the broker's reason:
both RabbitMQ and LavinMQ name the queue or exchange, and RabbitMQ also names the
setting and both values. The error then says how to fix it:

| Event id | What the broker refused | The fix |
|---|---|---|
| 1513 | A queue's own exchange | Delete the exchange, or turn on `RecreateChangedQueues`. |
| 1514 | A queue | Delete the queue (its messages go with it), or turn on `RecreateChangedQueues`. |
| 1515 | A dead-letter or retry exchange or queue | Delete the one that the reason names, or give the dead-letter exchange or queue another name. |
| 1516 | A message exchange that a queue subscribes to | Give the message a new exchange name (see [Changing a message's exchange type](#changing-a-messages-exchange-type)), make the settings match, or delete the exchange. |
| 1517 | A message exchange before a publish | The same as 1516. The publish throws. |
| 1518 | The fault exchange | Delete it, or set `Messaging:Options:FaultExchangeName` to another name. |

With `RecreateChangedQueues` on, the bus consumes a changed queue or queue
exchange as it is, so it logs no error for them. The one error it logs then is
1519, for a queue that needs a single active consumer and has none on the broker
(see [What to know](#what-to-know)). An exclusive queue is the exception: the bus
never re-creates one, so it still logs 1513 or 1514 for it and does not start.

## Configuration-driven Setup

Queue and message settings can be defined entirely in `appsettings.json`. The
`AddMessaging` call loads every section under `Messaging:Queues:*` and
`Messaging:Messages:*` into the runtime before running the configurator action.
Subsequent `ConfigureQueue` / `ConfigureMessage<T>` calls mutate the loaded
instances, with code taking precedence on conflict.

```json
{
  "Messaging": {
    "Options": {
      "DefaultTimeout": "00:00:30",
      "FaultExchangeName": "Fault.Exchange"
    },
    "Queues": {
      "order-events": {
        "PrefetchCount": 64,
        "ChannelCount": 2,
        "ConcurrencyLimit": 4,
        "IsQuorum": true,
        "DefaultRetryPolicy": {
          "MaxRetryCount": 3,
          "JitterFactor": 0.2,
          "Intervals": [ "00:00:01", "00:00:05", "00:00:30" ]
        }
      }
    },
    "Messages": {
      "Acme.Orders.OrderCreatedEvent": {
        "Exchange": "orders.events",
        "ExchangeType": "Topic",
        "Durable": true
      }
    }
  }
}
```

### Config-only setup

A service that only publishes can keep its messaging settings in
`appsettings.json`. It needs no queue, only `Messaging:Messages` and
`Messaging:Options`. The routing-key and correlation-id selectors and the JSON
settings are the exception: they need code.

```csharp
builder.AddMessaging(m => m.UseRabbitMq());
```

Consumers and subscriptions always come from code. Do not list a queue under
`Messaging:Queues` in a service that has no consumer for it. The bus consumes
every configured queue, so this service takes messages away from the real
consumer. A message that no consumer of the service handles goes to the
dead-letter queue, or is lost when the queue has none.

### Code-only override

Code values always win over configuration values:

```csharp
builder.AddMessaging(m =>
{
    m.UseRabbitMq();
    m.ConfigureQueue("order-events", q =>
    {
        q.ConfigureQueue(d => d.PrefetchCount = 128);  // overrides appsettings value
        q.AddConsumer<OrderCreatedConsumer>();
    });
});
```

### Merged

The common case — topology from config, consumer wiring from code:

```json
{ "Messaging": { "Queues": { "order-events": { "PrefetchCount": 64 } } } }
```

```csharp
m.ConfigureQueue("order-events", q => q.AddConsumer<OrderCreatedConsumer>());
// PrefetchCount=64 (from config) + OrderCreatedConsumer registration (from code)
```

## Observability

The RabbitMQ transport emits an `ActivitySource` named `"Vulthil.Messaging.RabbitMq"`
with `Producer`/`Consumer` spans for publish, send, request, and receive operations. Tag
conventions follow the OpenTelemetry messaging semantic conventions, with a few
Vulthil-specific tags (`vulthil.messaging.message_type`, `.retry_count`,
`.queue`).

`UseRabbitMq` registers the source with the application's `TracerProvider`
automatically, gated on the Aspire client's `DisableTracing` setting — so disabling
RabbitMQ tracing in Aspire suppresses the Vulthil spans too. If you bring your own
`TracerProvider` configuration, you can register the source manually:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddVulthilRabbitMqInstrumentation());
```

Failures and retries of one-way consumers are logged by the core `DeliveryDispatcher` (event ids
2200–2202). The RabbitMQ transport opens a logging scope for each delivery that carries the queue, the
routing key and the message type, so those entries show where the failure happened when your logging
provider includes scopes. Every failed attempt is also recorded as an exception event on the delivery's
`receive` span.

A request consumer that throws has none of these entries and no exception event, because its exception
goes back to the requester. The [built-in logging filter](#built-in-filters) logs it as a warning (event id 2002).

W3C trace context (`traceparent` / `tracestate`) propagation is handled by
`RabbitMQ.Client` itself, so producer-side activities link to consumer-side
activities on the receiving service without any extra setup.

### Metrics

The core `DeliveryDispatcher` counts what happens to each message, on a `Meter` named
`"Vulthil.Messaging"` (`MessagingTelemetry.MeterName`). Every transport that uses the dispatcher emits
these counters: RabbitMQ, the test harness and custom transports.

| Counter | Counts |
|---|---|
| `vulthil.messaging.consumed` | Each message that a consumer completed, and each request that it answered |
| `vulthil.messaging.retried` | Each failed attempt that is followed by a retry; a message that fails several times is counted each time |
| `vulthil.messaging.faulted` | Each message that a consumer failed for good, so its `Fault<T>` is published, and each request that it answered with a fault |

Each consumer of a message is counted separately. The tags show which consumer it was and what went wrong:

| Tag | On | Value |
|---|---|---|
| `vulthil.messaging.consumer` | All counters | The class names of the consumer and its message, joined by a colon. For a one-way consumer, the log entries 2200 and 2202 show the same text, so you can search the log for it |
| `error.type` | `retried` and `faulted` | The class name of the exception |

A message that a consume filter skips is not counted. The [inbox](inbox-pattern.md#metrics) counts the
duplicates that it skips on its own meter. A message that no consumer could receive, for example one
with an unknown type or a body that is not valid, is not counted either.

Alert on `vulthil.messaging.faulted`: each increase is a message that a consumer did not process.

`AddMessaging` registers the meter with OpenTelemetry. Turn that off in code, or with
`Messaging:Options:EnableMetrics` in configuration:

```csharp
m.ConfigureMessagingOptions(opts => opts.EnableMetrics = false);
```

If you build a `MeterProviderBuilder` yourself, use `metrics.AddVulthilMessagingInstrumentation()`.

## Health Checks

`UseRabbitMq` also registers a health check named
`"vulthil_messaging_rabbitmq_bus"` (tagged `ready`, `messaging`, `rabbitmq`). It
reports:

- `Unhealthy` ("RabbitMQ bus is starting.") until `RabbitMqBus.StartAsync` completes
  (topology declaration + consumer registration finished). A transient startup failure —
  for example a broker that is still coming up — is retried with backoff until it
  succeeds or the host stops, so the probe stays `Unhealthy` (and each failed attempt
  is logged) instead of faulting the host.
- `Healthy` ("RabbitMQ bus started.") after a successful startup.
- `Unhealthy` after startup while a consumer channel that the broker closed is not open
  again (error 1114, see
  [When the broker closes a consumer channel](#when-the-broker-closes-a-consumer-channel)).
  The description names each such channel by its queue and channel index. Only a
  connection recovery opens such a channel again, so when the state stays, restart the
  process. A lost connection does not change the state: Aspire's connection-level health
  check reports it. The check is tagged `ready`: a readiness probe
  then takes the instance out of service, and an orchestrator restarts it only when
  a probe that restarts (such as a liveness probe) uses this check.

Registration is gated on the Aspire client's `DisableHealthChecks` setting; set
that to `true` to suppress the health check alongside Aspire's connection-level
health check.

## Request/Reply

`IRequester` is registered automatically by `UseRabbitMq` and returns a typed
`Result<TResponse>`. It is a singleton, so a service of any lifetime can inject it, a hosted service included:

```csharp
public sealed class OrderLookupService(IRequester requester)
{
    public Task<Result<OrderDto>> GetAsync(Guid orderId, CancellationToken ct)
        => requester.RequestAsync<GetOrderRequest, OrderDto>(
            new GetOrderRequest(orderId), cancellationToken: ct);
}
```

The reply queue is created lazily on the first request, so producer-only services
that never call `RequestAsync` do not declare any reply infrastructure. The request's timeout
also bounds the wait for the reply queue: a request whose reply queue is not ready in time fails
with `Messaging.Request.Timeout`, and one whose reply queue cannot be declared fails with
`Messaging.Request.TransportUnavailable`.

### Configuring the request

`RequestAsync` accepts an optional `Func<IRequestContext, ValueTask>` to configure the
outgoing request. `IRequestContext` extends `IPublishContext` — so the routing key,
correlation id, and headers can be set just like a publish — and adds
`SetTimeout(TimeSpan)` for overriding the response timeout on a per-request basis:

```csharp
var result = await requester.RequestAsync<GetOrderRequest, OrderDto>(
    new GetOrderRequest(orderId),
    ctx =>
    {
        ctx.SetTimeout(TimeSpan.FromSeconds(5));
        ctx.AddHeader("priority", "high");
        return ValueTask.CompletedTask;
    },
    cancellationToken: ct);
```

A request cannot have a [delivery time](#delayed-messages): `SetDeliveryTime` throws `NotSupportedException`.

When no timeout is set on the context, the request falls back to
`Messaging:Options:DefaultTimeout` (see
[Configuration-driven Setup](#configuration-driven-setup)). A request that exceeds
its timeout completes with a `Result<TResponse>` failure carrying the
`Messaging.Request.Timeout` error code rather than throwing. Every error code a request can fail with is a constant on
`RequestErrorCodes` (in `Vulthil.Messaging.Abstractions`): `Timeout`, `Cancelled`, `TransportUnavailable`, `Publish`,
`Deserialize` and `Failure` — match on those instead of the strings.

### Reply wire format & correlation

Each request carries a dedicated **request id** (a fresh GUID per call) in the AMQP
`CorrelationId` property and the envelope's `requestId` field. The reply echoes it, and the
requester correlates the reply to the awaiting call by this id — independently of the business
`CorrelationId` (set via `UseCorrelationId` or `SetCorrelationId`), which is therefore free to
repeat across concurrent requests without colliding.

The reply is a normal `MessageEnvelope` (single-serialized, like every other message):

- **Success** carries the `TResponse` payload at the response type's URN.
- **Failure** carries an RPC fault at `urn:message:Vulthil:RpcFault` (the remote exception's
  type and message); the requester maps it to a `Result<TResponse>` failure with the
  `Messaging.Request.Failure` error code.
- A reply the requester cannot read (malformed, empty, or of an unexpected type) becomes a failure with the
  `Messaging.Request.Deserialize` error code; it never throws.

Every transport builds and reads replies through `Vulthil.Messaging.Transport.RpcReply`, so a reply means the same on
RabbitMQ and on the in-memory test harness.

A request consumer runs exactly once per request: a thrown exception becomes the fault reply
rather than entering the retry machinery, so retry policies do not apply to request consumers
(see [Retries](#retries)) — retry on the requesting side when a request should be re-attempted.
When a request consumer still runs at the shutdown deadline (see [Stopping Consumers](#stopping-consumers)),
its `CancellationToken` is canceled. When it stops on it, no reply is sent and the request stays unsettled, so
another instance can answer it, or the requester times out.

## Writing a Custom Transport

`Vulthil.Messaging` is also a *build-your-own-transport* SDK. The transport-agnostic
primitives live in the **`Vulthil.Messaging.Transport`** namespace, so a transport for a
broker other than RabbitMQ can be written in a separate package against the public surface
alone — the RabbitMQ transport uses nothing more.

A transport is the glue between the broker and these primitives:

| Concern | Primitive |
|---|---|
| Lifetime | `ITransport.StartAsync` — declare topology, then start consuming; `ITransport.WaitUntilReadyAsync` — complete once the topology exists; `ITransport.StopAsync` — stop consuming |
| Addresses | `MessageAddress` (parse an address, build or read a `queue:` address, write one into a header) + `MessageHeaders` (reserved header keys) |
| Execution plans | `MessageExecutionRegistry<DeliveryHandler>` + `DeliveryHandlerFactory` |
| Delivery rules | `DeliveryDispatcher` + your `IDeliveryPort` |
| Wire format | `MessageEnvelope` + `MessageEnvelopeFactory.Create` |
| Receive context | `MessageContext.CreateFromEnvelope` |
| RPC replies | `RpcReply` |

The messaging consumer host calls `StartAsync` when the application starts and `StopAsync` when the consumer host
stops: at shutdown, or when infrastructure such as `Vulthil.xUnit` pauses it around a test reset. After a stop, it
can call `StartAsync` again. Implement `StopAsync` to stop consuming and wait for the deliveries being handled until
its token, the stop deadline, fires; then end their handlers. Leave undelivered and unsettled messages with the
broker. The default `StopAsync` does nothing, which suits a transport without background consumers.

The outbox relay awaits `WaitUntilReadyAsync` before its first publish, so a relayed message does not reach the broker
before the queues and bindings that this host declares exist. Queues that other services declare are not covered, and
when the wait throws, the relay logs a warning and starts anyway. The default completes at once: a transport that
declares topology in `StartAsync` overrides it, as the RabbitMQ transport does (it completes once its topology is
declared and its consumers have started).

### 1. Build execution plans

`DeliveryHandlerFactory` turns each consumer registration into a `DeliveryHandler`: it resolves the consumer from
the attempt's scope, runs the consume filter pipeline, and, for a request consumer, builds the reply. Let
`MessageExecutionRegistry<DeliveryHandler>` assemble the per-message-type plans from the configured queues — it
handles URN keying, polymorphic fan-out (one handler per registration; the queue definition holds each registration
once), request-consumer uniqueness (at most one per message type per queue), each consumer's effective retry policy,
and partition attachment:

```csharp
var handlerFactory = new DeliveryHandlerFactory();
var registries = new Dictionary<string, MessageExecutionRegistry<DeliveryHandler>>();
foreach (var queue in provider.QueueDefinitions)
{
    var registry = new MessageExecutionRegistry<DeliveryHandler>(provider, handlerFactory);
    registry.RegisterQueue(queue);
    registries.Add(queue.Name, registry);
}
```

Plans are keyed by URN within a registry instance, so queues registered into the same instance accumulate their
handlers into one plan per message type. A broker delivers a distinct copy to each queue, so build one registry per
queue (as the RabbitMQ transport and the in-memory test harness do): a delivery then dispatches only the handlers
that its own queue registered. Register several queues in a single instance only when your transport dispatches
each produced message exactly once to all their consumers.

A transport that needs its own handler type can implement `IMessageHandlerFactory<THandler>` instead, but it then owns
every delivery rule of step 3 itself. It must also set `MessageContext.ConsumerType` for each consumer that it runs, as
`DeliveryHandlerFactory` does: the inbox needs it to tell the consumers of one message apart.

### 2. Produce

Implement the two raw terminals and register them: `ITransportPublisher`, and `ITransportSendEndpointProvider`,
which hands out one `ITransportSendEndpoint` per destination address. `AddPublishFiltering` then puts the public
`IPublisher` and `ISendEndpointProvider` in front of them. Register the transport itself too, because the host does not
start without an `ITransport`:

```csharp
services.AddSingleton<ITransport, MyTransport>();
services.AddSingleton<ITransportPublisher, MyPublisher>();
services.AddSingleton<ITransportSendEndpointProvider, MySendEndpointProvider>();
services.AddPublishFiltering();
```

The public facade runs the caller's `configure` callback and the publish filters on one `PublishContext` and gives
it a message id. Then it calls the terminal with the message and that resolved context. The outbox relay calls the
same terminal with the context it stored, without the filters. The terminal reads the resolved properties
(`MessageId`, `CorrelationId`, `RoutingKey`, `Headers`, …) and wraps the message in a `MessageEnvelope`.
`MessageEnvelopeFactory.Create` promotes the context's metadata to typed envelope fields and serializes the payload
as the message's runtime type. `CorrelationId` and `RoutingKey` are `null` when the caller did not set them, so apply the
selectors of the message configuration then:

```csharp
public async Task PublishAsync(object message, PublishContext context, CancellationToken cancellationToken)
{
    var configuration = provider.GetMessageConfiguration(message.GetType());
    var messageId = context.MessageId ?? Guid.CreateVersion7().ToString();
    var correlationId = context.CorrelationId
        ?? configuration.CorrelationIdFormatter?.Invoke(message)
        ?? Guid.CreateVersion7().ToString();
    var routingKey = context.RoutingKey ?? configuration.RoutingKeyFormatter?.Invoke(message) ?? string.Empty;

    var envelope = MessageEnvelopeFactory.Create(
        message, context, messageId, correlationId, configuration.Urn, provider.JsonSerializerOptions);
    var body = JsonSerializer.SerializeToUtf8Bytes(envelope, provider.JsonSerializerOptions);
    await broker.PublishAsync(configuration.Exchange, routingKey, body, cancellationToken);
}
```

Select the message configuration by the runtime type too (`message.GetType()`), so the URN and the body describe
the same type even when the caller holds the message as a base type or an interface.

`context.DeliveryTime` holds the time that the caller set with `SetDeliveryTime`. Hold the message until then, or throw
`NotSupportedException` when the broker cannot: a message that arrives at once can do harm that the caller does not
expect.

A requester creates its own `RequestContext` (step 4). It implements the `IRequestContext` that the caller's
`configure` callback writes to; read its resolved properties the same way.

### 3. Consume

In the receive loop, parse the envelope, resolve the plan by URN and deserialize the payload. Then hand the plan's
handlers to `DeliveryDispatcher` (registered by `AddMessaging`) with an `IDeliveryPort` for this delivery, and
settle the delivery the way the returned `DeliveryOutcome` says:

```csharp
var envelope = JsonSerializer.Deserialize<MessageEnvelope>(body, provider.JsonSerializerOptions)!;
var plan = registry.GetPlanByUrn(envelope.MessageType);
if (plan is null) { return; } // unknown type — drop or dead-letter

var message = envelope.Message.Deserialize(plan.MessageType.Type, provider.JsonSerializerOptions)!;
var outcome = await dispatcher.DispatchAsync(plan.Handlers, message, new MyDeliveryPort(envelope, delivery, stoppingToken));

switch (outcome.Settlement)
{
    case DeliverySettlement.Acknowledge: await delivery.AckAsync(); break;
    case DeliverySettlement.DeadLetter: await delivery.DeadLetterAsync(); break;
    case DeliverySettlement.RedeliverLater:
        await delivery.RedeliverAsync(outcome.RedeliveryHandlerIdentities, outcome.RedeliveryRetryCount, outcome.RedeliveryDelay);
        break;
    case DeliverySettlement.Abandon: break; // shutdown: leave it unsettled so the broker delivers it again
}
```

The port is the only broker-specific part of a delivery:

```csharp
internal sealed class MyDeliveryPort(MessageEnvelope envelope, MyDelivery delivery, CancellationToken stoppingToken) : IDeliveryPort
{
    public int RetryCount => delivery.RetryCount; // 0, or the round a redelivery carries
    public CancellationToken CancellationToken => stoppingToken;
    public bool CanRedeliverLater => true; // false when retries can only run in-process

    public MessageContext<TMessage> CreateContext<TMessage>(TMessage message, IServiceProvider services, int retryCount)
        where TMessage : notnull
        => MessageContext.CreateFromEnvelope(
            message, envelope, delivery.RoutingKey, redelivered: retryCount > 0, retryCount, replyToFallback: null,
            services.GetRequiredService<IPublisher>(), services.GetRequiredService<ISendEndpointProvider>(), stoppingToken);

    public Task WaitBeforeRetryAsync(TimeSpan delay) => Task.Delay(delay, stoppingToken);

    public Task PublishFaultAsync<TMessage>(Fault<TMessage> fault) where TMessage : notnull
        => delivery.TryPublishFaultAsync(fault); // best-effort: must not throw

    public Task SendReplyAsync(MessageEnvelope reply) => delivery.ReplyAsync(reply);
}
```

The dispatcher applies the delivery rules, so a custom transport gets them without writing them (the RabbitMQ
transport and the test harness run on it too):

- Handlers run in rounds, in plan order. Each later round runs only the handlers that failed in the round before,
  so a consumer that completed never runs twice.
- Every attempt gets its own DI scope, so one consumer's scoped state (for example an unsaved `DbContext`) never
  reaches another consumer.
- A failed consumer retries under its own policy until the policy's budget is spent or it throws an exception the
  policy ignores. Then its `Fault<T>` goes to `PublishFaultAsync` at once.
- Every completed, retried and failed consumer is counted (see [Metrics](#metrics)).
- Consumers that retry in the same round share one wait: the longest back-off their policies ask for. The wait
  runs in-process through `WaitBeforeRetryAsync`, unless `CanRedeliverLater` is `true` and no retrying policy is
  in-memory; then the outcome is `RedeliverLater`.
- A request consumer runs once and replies through `SendReplyAsync` (step 4). It never retries and never
  publishes a fault.
- When `CancellationToken` ends the delivery, the dispatcher stops: it sends no fault and no reply for the
  interrupted attempt, and the outcome is `Abandon`. A consumer's own `OperationCanceledException` while the token
  is still live is an ordinary failure.

A `RedeliverLater` outcome names the handlers the redelivery must run. On the redelivery, dispatch only the handlers
whose `DeliveryHandler.Identity` it names, from a port whose `RetryCount` is `outcome.RedeliveryRetryCount`.

When `plan.IsPartitioned`, serialize same-key deliveries through `plan.Partition` so per-key order is preserved
(the RabbitMQ transport lanes deliveries through a `Partitioner`). The `MessageEnvelope` also carries metadata for
the bare-JSON fallback — resolve unknown types via `provider.GetMessageType(urn)` / `registry.GetPlan(typeName)`.

### 4. RPC replies

A request consumer's handler builds its reply with `RpcReply` and hands it to `IDeliveryPort.SendReplyAsync`; the
transport only routes it to the requester. The reply is a `MessageEnvelope`: the `TResponse` payload at the
response type's URN on success, or an `RpcFault` at `RpcFault.UrnUri` on failure (`RpcReply.ShortCircuited` when a
consume filter ended the pipeline without a response). It echoes the request id and the business correlation id,
so Vulthil clients interoperate without a transport-specific reply contract. On the requesting side,
`RpcReply.ToResult<TResponse>(reply, provider)` turns the reply back into the `Result<TResponse>` the caller
receives.

Implement the requesting side as an `IRequester` and register it as a singleton, as the RabbitMQ transport and the
test harness do, so a service of any lifetime can inject it.

## Testing Messaging

`Vulthil.Messaging.TestHarness` provides an in-memory transport that runs your consumers with no broker and
captures produced and consumed messages for assertion. Compose it with `UseTestHarness()` (in place of a broker
transport) or swap an existing transport in an integration test with `ReplaceTransportWithTestHarness()`:

```csharp
builder.AddMessaging(messaging =>
{
    messaging.ConfigureQueue("orders", q => q.AddConsumer<OrderCreatedConsumer>());
    messaging.UseTestHarness();
});

// ...after building the host and publishing:
var harness = host.Services.GetRequiredService<ITestHarness>();
harness.Published<OrderCreatedEvent>().ShouldHaveSingleItem().Message.OrderId.ShouldBe(expectedOrderId);
harness.Consumed<OrderCreatedEvent>().ShouldHaveSingleItem();
```

The harness is built entirely on the `Vulthil.Messaging.Transport` SDK above, so it is also a worked example of a
custom transport, with its own `IDeadLetterReplayer`. See [Testing](testing.md#messaging-test-harness) for the full API (`Published`/`Sent`/
`Consumed`/`Requested`, the `Respond`/`Handle` response stubs, and the integration-test swap).
