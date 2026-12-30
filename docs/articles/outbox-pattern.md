# Outbox Pattern

The transactional outbox pattern guarantees that domain events raised by aggregate roots are published even if the process crashes after the database commit. The engine lives in `Vulthil.SharedKernel.Outbox`; `Vulthil.SharedKernel.Infrastructure` references it and adds the `DbContext` base and the `EnableOutboxProcessing` wiring.

## How It Works

1. During `SaveChanges`/`SaveChangesAsync` (both the synchronous and asynchronous paths are intercepted), a `SaveChangesInterceptor` serialises every pending domain event into an `OutboxMessage` row in the same database transaction.
2. The aggregate root's event collection is cleared.
3. A background service (`OutboxBackgroundService`) relays unprocessed outbox messages — woken once as soon as newly inserted outbox rows are durable (when the transaction that saved them commits, or right after a `SaveChanges` that ran outside a transaction) for low latency, and polling on an interval as the backstop. A save or commit that inserted no outbox rows never wakes it, so the relay's own bookkeeping cannot cut its failure back-off short.
4. Each message is routed by its `OutboxDestination` to the registered `IOutboxDispatcher` that handles it (in-process domain events by default, or the broker — see below).
5. Successfully relayed messages are marked as processed; failures are retried up to the configured maximum, after which the message is dead-lettered — its `FailedOnUtc` timestamp is set, it is no longer relayed until you [replay it](#replaying-dead-lettered-messages), an error is logged with the last failure (the `Error` column), and the `vulthil.outbox.dead_lettered` counter counts it (see [Observability](#observability)).

This guarantees **at-least-once delivery** because the event and the business data are committed atomically.

Relay order is best-effort, not a contract: messages are fetched oldest-first (`OccurredOnUtc`, then `Id`), but a
failed message does not block the rest of its batch — the batch keeps dispatching, so later messages overtake the
failure, which is retried on a later cycle (no head-of-line blocking). With `EnableParallelPublishing`, order
within a batch is not preserved at all. Consumers that need ordering must not rely on the outbox for it.

## Configuration

### Enable outbox processing during DbContext registration

`AddDbContext` is an extension on `IHostApplicationBuilder` (not `IServiceCollection`). Provider extensions such as `UseNpgsql` are called directly on the configurator — they register the EF Core context for you, so no separate `AddDbContext`/options callback is needed.

```csharp
builder.AddDbContext<AppDbContext>(config =>
{
    config
        .UseNpgsql(connectionStringKey)
        .EnableOutboxProcessing(o =>
        {
            o.BatchSize = 10;   // Messages fetched per poll cycle
            o.MaxRetries = 3;   // Delivery attempts before a message is dead-lettered
        });
});
```

### DbContext requirements

An outbox-enabled context implements `ISaveOutboxMessages`, which exposes the `OutboxMessages` `DbSet`. It needs no
base class:

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options), ISaveOutboxMessages
{
    public DbSet<User> Users => Set<User>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        modelBuilder.ApplyNpgsqlOutbox();
    }
}
```

`AddDbContext` throws at registration when outbox processing is enabled for a context that does not implement
`ISaveOutboxMessages`.

Apply the provider-optimized mapping in `OnModelCreating` by calling your provider's extension — `ApplyNpgsqlOutbox()`, `ApplyMySqlOutbox()`, `ApplySqlServerOutbox()`, or `ApplyCosmosOutbox()` (as shown above). The agnostic `ApplyOutbox()` is available for custom providers.

If the provider call is missing, the entity is still mapped by convention (the context exposes the `DbSet` and
`Id` is a conventional key), so the relay works — but without the provider's column types and pending-message index.
On [SQL Server](packages/vulthil-sharedkernel-infrastructure-sqlserver.md#several-relays) and
[MySQL](packages/vulthil-sharedkernel-infrastructure-mysql.md#several-relays) several relays then cannot share the work, and
on Cosmos DB the retention sweep [can delete a row](packages/vulthil-sharedkernel-infrastructure-cosmos.md#notes-on-cosmos-behavior)
that a replay makes pending at the same time.
The mapping deliberately stays in `OnModelCreating` rather than being applied by the host registration: design-time
tooling (`dotnet ef migrations add`, a design-time factory) builds the context without the host's services, and EF
Core 9+ refuses to migrate a model with pending changes, so the model must be complete in code.

The `OutboxMessage` entity is in a context's model, and its migrations, only when the context maps it: through the
`OutboxMessages` `DbSet` or an `Apply*Outbox()` call. A context that never uses the outbox leaves out both; an
outbox-enabled context must keep the mapping (the relay store refuses to run without it).

Only one outbox-enabled `DbContext` is supported per host: the relay and retention background services resolve a
single `IOutboxStore`, so calling `EnableOutboxProcessing()` for a second context throws an
`InvalidOperationException` at startup instead of silently leaving the first context's messages unrelayed. Other
contexts can still be registered: the unit of work then spans every context and commits the outbox-enabled one last
(see [Several DbContexts](packages/vulthil-sharedkernel-infrastructure.md#several-dbcontexts)). Each relay batch
runs in a transaction: through the context's `IUnitOfWork` when the context implements it, and on the context's
database otherwise. The Npgsql, MySQL, and SQL Server stores need it, because without a transaction their row-locking
fetch (`FOR UPDATE SKIP LOCKED`, or `UPDLOCK, READPAST` on SQL Server) would release its locks immediately and let
concurrent relay instances double-dispatch the same messages.

## Outbox Processing Options

| Property | Default | Description |
|---|---|---|
| `BatchSize` | 10 | Number of messages fetched per poll cycle |
| `MaxRetries` | 3 | Delivery attempts, the first one included, before a message is dead-lettered (`FailedOnUtc` set, no longer relayed) |
| `EnableParallelPublishing` | `false` | Publish messages in parallel within a batch (each dispatch runs in its own DI scope) |
| `MaxDegreeOfParallelism` | 4 | Maximum concurrent dispatches when `EnableParallelPublishing` is enabled (1 to 100) |
| `PollingInterval` | 2 seconds | Base wait between processing cycles (1 to 100 seconds) |
| `MaxPollingInterval` | 60 seconds | Maximum back-off wait (1 to 300 seconds, at least `PollingInterval`). The wait doubles up to it after a cycle that relays nothing (no pending messages, or every fetched message failed) and after a cycle that faults (for example while the database is unavailable) |
| `EnableTracing` | `true` | Carry the originating trace identifier when publishing |
| `EnableMetrics` | `true` | Register the relay's meter with OpenTelemetry (see [Observability](#observability)) |
| `Retention` | off | The sweep that deletes old rows (see [Retention](#retention)) |

You can lower `MaxRetries` while rows are pending. A pending row that already failed that many times gets one more attempt.
When that attempt fails, the row is dead-lettered, logged and counted like any other row.

### Dispatch scope

Each relay cycle runs in its own DI scope, and the store opens the relay transaction on that scope's `DbContext`.

- **In sequence** (the default), every message is dispatched in the relay's scope, as one step of the relay
  transaction. When a handler completes, the relay saves the changes it left pending. So the changes a handler makes
  and the messages it publishes transactionally commit together with the batch's processed marks, or roll back with
  them and the message is relayed again. When a handler fails, the relay rolls the transaction back to the savepoint it
  set before the handler ran and clears the change tracker: the failed handler's writes and publishes are undone, the
  next handler starts clean, and the failure is recorded and retried like any other. On PostgreSQL this also keeps the
  transaction usable after a failed statement, so one failing handler cannot stop the batch from being recorded. Some
  errors end the whole transaction instead, see
  [Errors that end the relay transaction](#errors-that-end-the-relay-transaction). A
  store without transactions (Cosmos DB) only clears the change tracker, so it cannot undo what a failed handler saved
  before it failed; keep relayed handlers idempotent.
- **In parallel** (`EnableParallelPublishing`), every message is dispatched in its own scope, so concurrent handlers
  never share the relay's `DbContext`. Their work is not part of the relay transaction: a handler saves its own
  changes, and a publish with no open transaction in its scope is sent directly.

### Errors that end the relay transaction

When messages are dispatched in sequence, an error in one handler can end the whole relay transaction, so no savepoint
is left to roll back to. A deadlock does this on
[MySQL](packages/vulthil-sharedkernel-infrastructure-mysql.md#errors-in-a-relayed-handler) and
[SQL Server](packages/vulthil-sharedkernel-infrastructure-sqlserver.md#errors-in-a-relayed-handler), and a lost
connection does it on every database. The writes of the messages before it in the batch are then gone too. The relay
handles this as follows:

- It stops the batch. The messages after the failed one are not dispatched, because their writes would be saved outside
  a transaction.
- It marks no message of the batch as processed, so no write is lost.
- It records the error and one more retry only for the message whose handler was running. That message is dead-lettered
  at `MaxRetries` as usual.
- It relays the other messages again in a later cycle.

Let such an error leave the handler. A handler that catches it and goes on writes outside the transaction: those writes
are saved at once, and the handler runs again later.

## Observability

The relay emits an `ActivitySource` named `"Vulthil.SharedKernel.Outbox"` (exposed as `OutboxTelemetry.ActivitySourceName`). When `EnableTracing` is on (the default), each relayed message starts an `OutboxPublishing` span parented on the trace that captured the row — the originating trace is carried forward through the `OutboxMessage.TraceParent`/`TraceState` columns stamped at capture — so the relay, which runs later on its own background service, still correlates back to the request that produced the message. A stored trace parent that is not a W3C trace context (an old hierarchical activity ID, or a value that other code wrote) never fails the delivery: the relay span then starts a new trace.

`AddOutboxEngine` (called by `EnableOutboxProcessing`) registers the source with OpenTelemetry automatically when `EnableTracing` is on (the default), so the spans reach whatever tracer the application has configured without extra wiring. If you build a `TracerProviderBuilder` yourself, the same registration is available as `tracing.AddVulthilOutboxInstrumentation()` — sugar for `AddSource(OutboxTelemetry.ActivitySourceName)`.

The relay also emits **metrics** on a `Meter` named `OutboxTelemetry.MeterName` (`"Vulthil.SharedKernel.Outbox"`). `AddOutboxEngine` auto-registers the meter with OpenTelemetry when `EnableMetrics` is on (the default); for a hand-built `MeterProviderBuilder`, use `metrics.AddVulthilOutboxInstrumentation()`.

| Counter | Counts |
|---|---|
| `vulthil.outbox.relayed` | Each message the relay delivered |
| `vulthil.outbox.failed` | Each failed delivery attempt; a message that fails several times is counted each time |
| `vulthil.outbox.dead_lettered` | Each message the relay gave up on: its last allowed attempt failed, so it is dead-lettered and no longer relayed |

Alert on `vulthil.outbox.dead_lettered`: each increase is a message that is not delivered unless someone acts on it. The error log names the message but does not carry its content; only the dead-lettered row does, so keep it long enough to act on (see `DeadLetterRetentionPeriod` under [Retention](#retention)). After you fix the cause, [replay the message](#replaying-dead-lettered-messages).

## Replaying Dead-lettered Messages

After you fix the cause, `IOutboxDeadLetterReplayer` makes dead-lettered rows pending again and wakes the relay. `AddOutboxEngine` (called by `EnableOutboxProcessing`) registers it. The library adds no endpoint, so call it from your own admin endpoint or job:

```csharp
app.MapPost("/admin/outbox/replay", async (IOutboxDeadLetterReplayer replayer, CancellationToken ct) =>
{
    var replayed = await replayer.ReplayAllAsync(ct);
    return TypedResults.Ok(replayed);
}).RequireAuthorization("admin");
```

`ReplayAllAsync` takes every row that was dead-lettered before the call. `ReplayAsync(messageIds)` takes only the rows with the given ids: the relay's error log names the id, and a query for rows with a `FailedOnUtc` lists them. Both return the number of rows that are pending again.

What to know:

- **The message gets its full number of attempts again** (`MaxRetries`). A message that fails again is dead-lettered again, and the next call can replay it.
- **The message keeps its id.** A bus message keeps its broker message id too, so a consumer with an [inbox](inbox-pattern.md) skips it when it handled the message before. A domain event runs all of its handlers again.
- **The call is not part of your transaction.** It uses its own service scope and saves the rows in small steps. A call that stops early keeps the rows that it changed; call it again for the rest.
- **Replayed messages go first.** The relay takes the oldest messages first, so newer messages wait behind them. When you have many dead-lettered rows, replay them by id in smaller groups.
- **A custom store needs `IOutboxDeadLetterStore`.** The EF Core store implements it. For a store that does not, the call throws a `NotSupportedException`.

## Retention

Processed and dead-lettered rows remain in the `OutboxMessages` table after relay, so the table grows unbounded unless they are pruned. Opt into a retention sweep — a background service that periodically deletes terminal rows older than a window — by enabling `Retention` on the outbox options:

```csharp
.EnableOutboxProcessing(o =>
{
    o.Retention.Enabled = true;                                    // turn the sweep on
    o.Retention.RetentionPeriod = TimeSpan.FromDays(7);            // delete processed rows older than this
    o.Retention.DeadLetterRetentionPeriod = TimeSpan.FromDays(30); // delete dead-lettered rows older than this
    o.Retention.SweepInterval = TimeSpan.FromHours(1);
    o.Retention.BatchSize = 1000;
});
```

`AddOutboxEngine` (called by `EnableOutboxProcessing`) registers the sweep only when `Retention.Enabled` is set, so it costs nothing when off.

| `Retention` property | Default | Description |
|---|---|---|
| `Enabled` | `false` | Whether the retention sweep runs |
| `RetentionPeriod` | 7 days | How long a processed row is kept, and a dead-lettered row when `DeadLetterRetentionPeriod` is not set |
| `DeadLetterRetentionPeriod` | not set | How long a dead-lettered row is kept; `TimeSpan.MaxValue` keeps dead-lettered rows until you delete them |
| `SweepInterval` | 1 hour | Delay between sweeps |
| `BatchSize` | 1000 | Rows deleted per batch within a sweep |

A dead-lettered row is the only copy of a message the outbox gave up on, so set `DeadLetterRetentionPeriod` longer than the time your team needs to act on the `vulthil.outbox.dead_lettered` alert; processed rows can still go after the shorter `RetentionPeriod`.

The sweep deletes rows whose `ProcessedOnUtc` is older than `RetentionPeriod` and rows whose `FailedOnUtc` is older than `DeadLetterRetentionPeriod` (or `RetentionPeriod` when it is not set); **pending rows are never touched**, and a dead-lettered row that a [replay](#replaying-dead-lettered-messages) makes pending while the sweep runs is kept. It runs through the registered `IOutboxStore` when it implements `IOutboxRetentionStore` (the EF Core store does; a custom store that doesn't gets a one-time warning and the sweep is skipped) — every store deletes at most `BatchSize` rows per call (relational providers select the oldest eligible keys and delete them set-based with `ExecuteDelete`; the Cosmos store deletes them one by one), so a large backlog is drained in bounded, short-lived batches, and the **same sweep covers Cosmos** (a Cosmos container TTL is not used, because it cannot tell a pending row from a relayed one and could expire an undelivered message).

## Custom Outbox Store

The relay engine talks to the database through an EF-free `IOutboxStore` (in `Vulthil.SharedKernel.Outbox`). The EF
implementation lives in `Vulthil.SharedKernel.Outbox.EntityFrameworkCore` (`EntityFrameworkOutboxStore<TContext>`),
and each provider supplies a subclass — `RelationalOutboxStore<TContext>` (the `ExecuteUpdate` base, which also
composes the row-locking fetch from the model's mapped identifiers), `NpgsqlOutboxStore<TContext>` /
`MySqlOutboxStore<TContext>` (which pass it `FOR UPDATE SKIP LOCKED`), `SqlServerOutboxStore<TContext>` (which writes
its own `SELECT TOP` statement with locking hints), and `CosmosOutboxStore<TContext>`
(best-effort, no transaction). A provider's `UseNpgsql`/`UseMySql`/`UseSqlServer`/`UseCosmos`
selects the store; you can supply your own by implementing `IOutboxStore` (or deriving from the EF base) and
registering it with `UseOutboxStore<TStore>()`:

```csharp
config
    .UseNpgsql(connectionStringKey)
    .UseOutboxStore<CustomOutboxStore<AppDbContext>>()
    .EnableOutboxProcessing(o =>
    {
        o.BatchSize = 50;
    });
```

The provider extensions propose their store with `UseDefaultOutboxStore<TStore>()`, which only takes effect when no
store was selected, so `UseOutboxStore` wins wherever it sits in the chain. A custom provider package should call the
same method instead of overwriting the application's selection.

The store owns the relay's transactional boundary; the engine owns the relay cycle. The engine calls
`RunRelayUnitAsync` once per cycle, and a store implements it like this:

1. Open the transaction (inside the store's retrying execution strategy, if it uses one).
2. Call the unit with an `IOutboxRelayUnit`. Its `ClaimAsync` fetches up to the requested number of pending messages
   with a retry count below its `maxRetries` argument, and locks them where the provider can. The engine passes
   `int.MaxValue` there, so it also claims a message that is at or above a lowered `MaxRetries`. Its `RunStepAsync`
   runs the dispatch of one claimed message that shares the relay's scope (dispatched in sequence): when the step completes, it saves the changes the
   step left pending, so they commit with the batch; when the step or that save throws, it undoes the step's work
   without ending the transaction (a rollback to a savepoint where the provider has one, and the step's tracked
   changes forgotten) and rethrows. When the transaction itself is over, it throws `OutboxTransactionEndedException`;
   the engine lets that exception leave the unit and records the failure in a unit of its own. A store without a relay transaction (Cosmos DB) saves each step's changes at once
   and, when a step throws, only forgets the tracked changes. Its `RecordAsync` marks the relayed messages
   processed, records each failure, dead-letters a message that is at or above the retry limit, and returns the ids of the
   messages it dead-lettered. It ignores a failure of a message that is no longer pending. The engine counts them on `vulthil.outbox.dead_lettered` once the unit commits.
3. Commit when the unit returns, and roll back when it throws.

The engine decides the batch size, the dispatch (in sequence or in parallel, see [Dispatch scope](#dispatch-scope)),
the retry limit, and when the next cycle runs. A retrying execution strategy can run the unit more than once, so start
each run from a clean state. Messages that an abandoned run already dispatched are dispatched again, which
at-least-once delivery allows. Deriving from `EntityFrameworkOutboxStore<TContext>` gives you all of this; override
`FetchMessagesAsync` for row locking, `UpdateMessagesAsync` for set-based marking (it returns the ids of the messages
it dead-lettered), `BeginTransactionAsync` for a provider without transactions, `DeleteProcessedAsync` for a provider
without `ExecuteDelete`, or `HasTransactionEnded` for a provider that ends a transaction without a sign that EF Core,
the ADO.NET transaction or a savepoint shows.

Two features use an interface of their own next to `IOutboxStore`, so a store can leave them out:
`IOutboxRetentionStore` for the [retention sweep](#retention) and `IOutboxDeadLetterStore` for the
[replay of dead-lettered messages](#replaying-dead-lettered-messages). The EF base implements both.

## One outbox, multiple sinks

The relay engine is sink-agnostic: each `OutboxMessage` carries an `OutboxDestination` discriminator, and the
relay cycle routes it to the registered `IOutboxDispatcher` whose `Handles(destination)` is true. The
in-process domain-event dispatcher is registered by default; other sinks plug in and coexist in the **same** outbox
table and relay, so an application never carries more than one outbox table regardless of how many sinks it uses.

Every row stores its message type by name: the type's full name (`Type.FullName`), without the assembly, so a row
stays readable when the assembly version changes. The name of a generic type is the exception: it holds the assembly
name and version of each type argument. `OutboxMessageTypes.NameOf` produces the name, and
`OutboxMessageTypes.Resolve` finds the type again among the assemblies loaded in the relay process, so a custom sink
reads rows the same way the built-in dispatchers do. The relay fails a row when no loaded assembly defines its type,
or when two loaded assemblies define different types with that name; the row is then retried like any other failure.
Broker messages are serialized with the messaging JSON settings, and domain events with the default
`System.Text.Json` settings.

## Transactional bus-publish outbox

`Vulthil.Messaging.Outbox` adds a sink for the message broker. A publish/send filter captures any message published
while a database transaction is open into the same outbox table (atomically with the business changes); the relay
sends it to the broker after the transaction commits, carrying a **stable message id** so a redelivered relay is
deduplicated by the receiving [inbox](inbox-pattern.md) — end-to-end effectively-once. A publish issued with no
active transaction is sent directly.

```csharp
builder.AddDbContext<AppDbContext>(config => config.UseNpgsql("Default").EnableOutboxProcessing());

builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();
    messaging.AddTransactionalOutbox();
});
```

For the complete producer-plus-consumer wiring in one place, see [Transactional Messaging](transactional-messaging.md).

Capture is relational-only (it enlists in the ambient transaction); the relay works on any provider. It is built on
the general publish/send **filter pipeline** (`IPublishFilter`, registered via `AddPublishFilter<T>()`), which is the
publish-side counterpart to consume filters and can host other cross-cutting concerns.

Two pipeline consequences to know: capturing **short-circuits** the pipeline, so publish filters registered after
`AddTransactionalOutbox()` never see a captured message; and the relay publishes captured messages straight through
the transport, **bypassing the publish-filter pipeline entirely** (nothing runs twice, but nothing else observes the
relayed publish either). Register any filter that must observe every outgoing message *before*
`AddTransactionalOutbox()`. Request/reply is unaffected — requests never flow through the publish filters and are
never captured (a request awaiting a synchronous reply cannot be deferred to a relay).

The capture preserves the publish faithfully: the message id, correlation id, routing key, send destination, custom
headers, and the current trace context (`TraceParent`/`TraceState`, when tracing is enabled) are stored with the row
and re-applied on relay — the relayed publish runs under an activity linked to the capturing trace. Headers persist
as JSON, so a string, a boolean or a number is the same in `IMessageContext.Headers` for a relayed message and a
directly-published one. A consumer that reads the raw AMQP headers can see a smaller number type (a `long` that fits in
an `int`), also inside a dictionary or a list. See [Header values](messaging.md#header-values-on-the-consume-side) for the
values that a header can hold.

A [delivery time](messaging.md#delayed-messages) is stored with the row too. It is absolute, so it does not move when
the commit or the relay is late, and the relay publishes the message right after the commit: the broker holds it, not
the outbox table. A broker that cannot hold the message is a failure at the relay, not at the publish call. The row is
retried and then dead-lettered like any other failed row.

On startup the relay waits for the broker transport to finish declaring its subscriber topology (exchanges, queues,
and bindings) before its first publish — otherwise the commit-time trigger could relay a message before the
subscriber queues exist, and a pub/sub message with no bound queue is silently dropped. This is wired automatically
by `AddTransactionalOutbox` via an `IOutboxRelayGate` that awaits `ITransport.WaitUntilReadyAsync`; the relay starts
immediately when no gate is registered.

### Establishing the transaction

Capture only happens when a database transaction is open around the publish — otherwise the message is sent
directly. The transaction is established by one of:

- **Commands** — mark them `ITransactionalCommand<T>` and register `AddTransactionalPipelineBehavior()`; the
  behavior runs the command in a transaction.
- **Consumers** — the [inbox](inbox-pattern.md) opens one, or call `messaging.AddTransactionalConsumer<TMessage>()`
  to run a consumer in a transaction without the inbox. The two compose: if the inbox is also enabled it opens the
  transaction and the consume filter joins it rather than nesting.
- **Anything else** — wrap the work in `IUnitOfWork.ExecuteInTransactionAsync(...)`. Changes made before the call
  are saved in the transaction. A transient-fault retry re-runs the operation from a clean change tracker, so load
  and change the entities inside the operation; when unsaved changes from before the call would be lost, the retry
  throws instead. A rollback clears the change tracker, so a later save writes neither the changes nor the captured
  messages of the failed operation (see [Transactional](cqrs-pipeline.md#transactional)).

Ambient `System.Transactions.TransactionScope` transactions are **not supported**: the capture gate checks for an
Entity Framework Core transaction specifically, and EF Core does not surface an ambient scope as one. Publishing
inside a `TransactionScope` with no EF Core transaction throws `NotSupportedException` rather than silently
publishing directly while the scope is still uncommitted (a ghost message on rollback) — establish the transaction
with one of the options above instead. Full ambient-scope support may be added in the future; it is deferred over
provider enlistment edge cases.

## Typical Flow

```
Aggregate.Raise(event)
    ↓
SaveChangesAsync  →  OutboxMessage row inserted (same transaction)
    ↓
OutboxBackgroundService runs a relay cycle
    ↓
Relay cycle claims a batch and dispatches each message (domain events via IDomainEventPublisher)
    ↓
Message marked as processed (or retried on failure, then dead-lettered after MaxRetries)
```

## When to Use

- You need reliable event delivery across service boundaries.
- You want to avoid dual-write problems (writing to the database and a message broker in separate transactions).
- Your domain events trigger side-effects in other bounded contexts or external systems.
