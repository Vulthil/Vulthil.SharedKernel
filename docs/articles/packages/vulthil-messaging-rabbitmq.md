# Vulthil.Messaging.RabbitMq

Use `Vulthil.Messaging.RabbitMq` to run the messaging abstractions over RabbitMQ.

## When to use

- RabbitMQ exchanges/queues as the transport
- Production messaging with broker-backed delivery

## Pattern

- Keep RabbitMQ-specific settings near startup wiring
- Tune exchange/queue settings per workload
- Keep business handlers transport-agnostic

## Usage

### Registration

```csharp
builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();

    messaging.ConfigureQueue("order-events", queue =>
    {
        queue.AddConsumer<OrderCreatedConsumer>();
        queue.ConfigureQueue(q => q.PrefetchCount = 32);
    });
});
```

### Connection

`UseRabbitMq()` uses the Aspire client for RabbitMQ and reads the connection string `ConnectionStrings:rabbitMq`. In an
Aspire AppHost, give the RabbitMQ resource the same name. The optional parameters change the name, the settings of the
Aspire client and the `ConnectionFactory`:

```csharp
messaging.UseRabbitMq(
    "my-broker",
    configureSettings: settings => settings.DisableHealthChecks = true,
    configureConnectionFactory: factory => factory.ClientProvidedName = "orders");
```

### Exchange type

A queue's own exchange must stay `Fanout`: `UseRabbitMq` checks this at startup and stops the host otherwise. To route
selectively, set the exchange type of the message and subscribe with a binding pattern (see
[Messaging — Routing Keys](../messaging.md#routing-keys)).

### Queue settings via configuration

Queue settings can be bound from `appsettings.json` under `Messaging:Queues:{name}`:

```json
{
  "Messaging": {
    "Queues": {
      "order-events": {
        "PrefetchCount": 64,
        "ChannelCount": 2,
        "ConcurrencyLimit": 4
      }
    }
  }
}
```

### Effective concurrency

The three queue knobs combine. Each channel has its own consumer: `PrefetchCount` is its window of
unacknowledged deliveries, and `ConcurrencyLimit` is how many handlers it runs at the same time. A handler keeps
its delivery unacknowledged until it finishes, so a channel runs at most the lower of the two. For the queue that
gives up to **`ChannelCount × PrefetchCount`** messages in flight and up to
**`ChannelCount × min(PrefetchCount, ConcurrencyLimit)`** handlers in parallel. A `PrefetchCount` of 0 sets no
window. Keep `PrefetchCount` at or above `ConcurrencyLimit`: the bus logs a warning at start for a queue where it
is lower.

- **Single active consumer:** the broker keeps one consumer of the queue active, across every channel and every
  instance, and the others stand by. Then at most `PrefetchCount` messages are in flight and at most
  `min(PrefetchCount, ConcurrencyLimit)` handlers run, whatever `ChannelCount` is. The order holds only with
  `ConcurrencyLimit = 1` (see
  [Ordering across instances](../messaging.md#ordering-across-instances-single-active-consumer)).
- **Partitioned queue:** forced to a single channel with ordered dispatch, so `ConcurrencyLimit` does not apply.
  Parallelism comes from the partition lanes, so `PrefetchCount` and the partition count both limit it. A key always
  uses the same lane, and several keys can share one.

### Transport options

Transport tuning binds from the `Messaging:RabbitMq` section and can be overridden in
code (code takes precedence). The publisher pools channels for concurrent publishing —
each leased channel awaits its own publisher confirm — so `PublishChannelPoolSize`
(default `10`) bounds how many publishes can be in flight at once, together with the copies that
the consumers publish for a [delayed retry](../messaging.md#when-the-broker-does-not-store-the-retry-copy).

```json
{
  "Messaging": {
    "RabbitMq": {
      "PublishChannelPoolSize": 32
    }
  }
}
```

```csharp
messaging.UseRabbitMq(configureTransport: options =>
{
    options.PublishChannelPoolSize = 32;
});
```

The same section holds the options that keep the topology on the broker up to date: `RemoveStaleBindings`,
`RecreateChangedQueues`, `ManagementUri` and `TopologyCheckInterval`. See
[Messaging — Removing Stale Bindings](../messaging.md#removing-stale-bindings) and
[Messaging — Re-creating Changed Queues](../messaging.md#re-creating-changed-queues).

### Delayed messages

A message with a delivery time (`context.SetDeliveryTime(...)`) waits in the broker until then. This needs RabbitMQ 4.4
or later on every node, and a quorum queue. The publish throws `NotSupportedException` on an older broker and on
LavinMQ. See [Messaging — Delayed Messages](../messaging.md#delayed-messages).

### Replay dead-lettered messages

`UseRabbitMq` registers an `IDeadLetterReplayer`. It moves the messages of a queue's dead-letter queue back to that
queue, each one after the broker confirmed the new copy:

```csharp
var replayed = await replayer.ReplayAsync("order-events", maximum: 100, cancellationToken);
```

See [Messaging — Replaying Dead-lettered Messages](../messaging.md#replaying-dead-lettered-messages) for what a
replay does with several consumers, the inbox, and a shared dead-letter queue.

### Connection recovery

Connection and channel recovery is handled by `RabbitMQ.Client` (automatic + topology recovery, on by default
via the Aspire client), so a dropped connection re-establishes along with its queues, consumers, and the
request/reply listener's reply queue. A request in flight *during* a disconnect can still time out — its reply is
lost with the connection — and is retried by your own policy, not the transport.

### Tracing and health checks

`UseRabbitMq` registers an OpenTelemetry `ActivitySource`
(`"Vulthil.Messaging.RabbitMq"`) and a health check
(`"vulthil_messaging_rabbitmq_bus"`). The check is `Unhealthy` until the bus has
started, and later while a consumer channel that the broker closed is not open again. Both registrations are gated on the Aspire
client's `DisableTracing` / `DisableHealthChecks` flags, so the toggles propagate
through to the Vulthil instrumentation. See
[Messaging — Observability](../messaging.md#observability) and
[Messaging — Health Checks](../messaging.md#health-checks). The message counters come from
`AddMessaging`, not from the transport: see [Messaging — Metrics](../messaging.md#metrics).
