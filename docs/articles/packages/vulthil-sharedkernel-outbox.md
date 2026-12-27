# Vulthil.SharedKernel.Outbox

The transactional **outbox engine** — the message-capture model, the relay processor and background service, the
pluggable sinks (`IOutboxDispatcher`), the commit-time relay signal/gate, and the persistence-agnostic `IOutboxStore`
seam. It has **no EF Core dependency**; the EF implementation lives in
[`Vulthil.SharedKernel.Outbox.EntityFrameworkCore`](vulthil-sharedkernel-outbox-entityframeworkcore.md).

## When to use

- You normally consume the outbox transitively. Reference `Vulthil.SharedKernel.Infrastructure` and call
  `EnableOutboxProcessing()` — it hosts this engine and adds the `DbContext` base + DI wiring.
- Reference this package **directly** only when you need the EF-free engine contracts — for example a messaging
  bridge such as `Vulthil.Messaging.Outbox`, which captures and relays broker messages through `IOutboxStore` and
  depends on the engine alone (no EF Core, no infrastructure package).

## Pattern

- One `OutboxMessages` table, one relay; rows are routed by an `OutboxDestination` discriminator to the registered
  `IOutboxDispatcher`, so in-process domain events and broker messages share a single outbox.
- A row stores its message type's full name: `OutboxMessageTypes.NameOf` names the type on capture, and
  `OutboxMessageTypes.Resolve` finds it again on relay. A row fails when no loaded assembly defines its type, or when
  two loaded assemblies define different types with that name.
- The engine relies on `IOutboxStore` for both capture (`AddOutboxMessage`/`SaveChangesAsync`/`IsInTransaction`) and
  the relay's transactional boundary (`RunRelayUnitAsync`, which hands the engine an `IOutboxRelayUnit` to claim a
  batch, run each in-scope dispatch as a step, and record its outcomes); the EF implementation and provider stores
  supply the transaction and row-locking.
  The engine owns the relay cycle itself: batch size, dispatch, retry limit and back-off. `AddOutboxEngine` registers
  the engine's own internals.
- Relay spans are emitted on the `ActivitySource` `"Vulthil.SharedKernel.Outbox"` (`OutboxTelemetry.ActivitySourceName`),
  auto-registered with OpenTelemetry by `AddOutboxEngine` (manual: `tracing.AddVulthilOutboxInstrumentation()`).
- Relay metrics (counters `vulthil.outbox.relayed`, `vulthil.outbox.failed` and `vulthil.outbox.dead_lettered`) are emitted on a `Meter` (`OutboxTelemetry.MeterName`),
  auto-registered by `AddOutboxEngine` when `EnableMetrics` is on (manual: `metrics.AddVulthilOutboxInstrumentation()`).
  Alert on `vulthil.outbox.dead_lettered`: it counts each message the relay gave up on.
- `IOutboxDeadLetterReplayer` makes dead-lettered rows pending again, all of them or by id, and wakes the relay (see
  [Replaying dead-lettered messages](../outbox-pattern.md#replaying-dead-lettered-messages)). The store does the work
  through `IOutboxDeadLetterStore`, which the EF implementation has.
- Opt into a retention sweep via `EnableOutboxProcessing(o => o.Retention.Enabled = true)` to periodically delete processed and dead-lettered rows
  older than a window (relational set-based `ExecuteDelete`; the same sweep covers Cosmos). `Retention.DeadLetterRetentionPeriod`
  can keep dead-lettered rows longer than processed ones.

See the [Outbox Pattern](../outbox-pattern.md)
article for the design, the pluggable-sink model, and the commit-time trigger.
