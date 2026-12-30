# Vulthil.Messaging.TestHarness

An in-memory messaging transport for tests. It runs your consumers with no broker and captures every produced
and consumed message for assertion. Built entirely on the public `Vulthil.Messaging.Transport` SDK, so it
assembles the same execution plans (consumers, polymorphic dispatch, per-consumer retry resolution) from your
queue configuration that a real transport would.

## When to use

- Component/unit tests that assert published, sent, consumed, or requested messages
- Integration tests that exercise the production composition without a broker
- Standing in for an external service (mock a request reply or a downstream event handler)

## Pattern

- Dispatch is synchronous: when a publish/send/request call returns, every consumer it triggered has run — no polling
- A message with a delivery time waits for the registered `TimeProvider`: move a fake clock, then await
  `WaitForDueMessagesAsync()` (see [Messages with a delivery time](../testing.md#messages-with-a-delivery-time))
- Routing follows the broker: a publish reaches every queue whose subscription matches the exchange type and the routing
  key of the message, each with its own copy; a send reaches only the queue that its address names, and a send to a
  queue that the application does not configure runs none of its consumers. `Sent<T>()` captures every send with its `DestinationAddress`
- A one-way consumer's exception does **not** propagate to the publisher/sender: the consumer is retried per its
  resolved retry policy, in rounds that re-run only the consumers that failed (attempts run back-to-back, without
  the configured delays), then a `Fault<T>` is published and captured — assert it via
  `Published<Fault<TMessage>>()`. As on the broker, the fault never reaches an `IConsumer<Fault<TMessage>>`. A
  request consumer's exception becomes a failed `Result<TResponse>` on the requesting side
- An exception of a `Handle` stub does not change the delivery: the call of the test throws it after the delivery is
  complete, also when a consumer published the message (see [Stubs that throw](../testing.md#stubs-that-throw))
- A queue that cannot read a message dead-letters it, as on the broker, and the call of the test throws the exception (see
  [Messages that cannot be read](../testing.md#messages-that-cannot-be-read))
- A queue with no consumer for a message that is sent to it dead-letters the message, as on the broker. The send completes,
  and the harness logs a warning (see [Messages that no consumer handles](../testing.md#messages-that-no-consumer-handles))
- The harness registers an `IDeadLetterReplayer`: a message that failed for good, or that the queue rejected, is kept when
  the queue has a dead-letter queue, and a replay delivers it to that queue again
- Some things differ from RabbitMQ, such as request timeouts (see
  [What the harness does not simulate](../testing.md#what-the-harness-does-not-simulate))
- Keep assertions on `ITestHarness` deterministic and explicit; `Clear()` between phases
- `Vulthil.xUnit` resets the harness after each test: it clears the captured messages, the dead-lettered messages and
  the messages that wait for their delivery time, and removes the stubs (see
  [Resetting between tests](../testing.md#resetting-between-tests))

## Usage

### Compose the harness (unit/component tests)

```csharp
var builder = Host.CreateApplicationBuilder();
builder.AddMessaging(messaging =>
{
    messaging.ConfigureQueue("orders", q => q.AddConsumer<OrderCreatedConsumer>());
    messaging.UseTestHarness();
});
using var host = builder.Build();
using var scope = host.Services.CreateScope();

var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
var harness = host.Services.GetRequiredService<ITestHarness>();

await publisher.PublishAsync(new OrderCreatedEvent(orderId));

harness.Published<OrderCreatedEvent>().ShouldHaveSingleItem().Message.OrderId.ShouldBe(orderId);
harness.Consumed<OrderCreatedEvent>().ShouldHaveSingleItem();
```

### Mock responses

```csharp
// Answer a request as an external service would (takes precedence over a real request consumer):
harness.Respond<GetWeatherRequest, WeatherForecast>(ctx => new WeatherForecast(ctx.Message.City, 20));

// React to a published/sent message as a fake downstream service:
harness.Handle<OrderShippedEvent>(ctx => { observed.Add(ctx.Message.OrderId); return Task.CompletedTask; });
```

### Swap the transport in integration tests

Call `ReplaceTransportWithTestHarness()` from a test host's service hook to replace the registered broker
transport with the harness, leaving production code untouched:

```csharp
builder.ConfigureServices(services => services.ReplaceTransportWithTestHarness());
```

See the [Testing guide](../testing.md#messaging-test-harness) for the full API and details.
