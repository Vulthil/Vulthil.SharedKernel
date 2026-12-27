# Vulthil.Messaging.Abstractions

Use `Vulthil.Messaging.Abstractions` as the stable contract package.

## When to use

- Sharing consumer/publisher contracts across projects
- Defining request/reply contracts independently of transport

## Pattern

- Keep only interfaces/contracts in this package
- Avoid transport-specific types here
- Version contracts carefully for compatibility

## Usage

### Defining a consumer

```csharp
public sealed class OrderCreatedConsumer : IConsumer<OrderCreatedEvent>
{
    public Task ConsumeAsync(
        IMessageContext<OrderCreatedEvent> messageContext,
        CancellationToken cancellationToken)
    {
        var order = messageContext.Message;
        // Process the event
        return Task.CompletedTask;
    }
}
```

### Defining a request/reply consumer

```csharp
public sealed class GetOrderConsumer : IRequestConsumer<GetOrderRequest, OrderDto>
{
    public Task<OrderDto> ConsumeAsync(
        IMessageContext<GetOrderRequest> messageContext,
        CancellationToken cancellationToken)
    {
        // Fetch and return the order
        return Task.FromResult(new OrderDto());
    }
}
```

### Publishing messages

```csharp
await publisher.PublishAsync(new OrderCreatedEvent(orderId), cancellationToken: ct);
```

Set a delivery time to let consumers get the message only later (RabbitMQ 4.4 or later and a quorum queue, see
[Messaging — Delayed Messages](../messaging.md#delayed-messages)):

```csharp
await publisher.PublishAsync(new PaymentReminder(orderId), context =>
{
    context.SetDeliveryTime(DateTimeOffset.UtcNow.AddHours(24));
    return ValueTask.CompletedTask;
}, ct);
```

### Request/reply

```csharp
Result<OrderDto> result = await requester.RequestAsync<GetOrderRequest, OrderDto>(
    new GetOrderRequest(orderId), cancellationToken: ct);
```

Pass an optional `Func<IRequestContext, ValueTask>` to configure the request. The
context exposes the `IPublishContext` members (routing key, correlation id,
headers) plus `SetTimeout` for overriding the default response timeout per request:

```csharp
Result<OrderDto> result = await requester.RequestAsync<GetOrderRequest, OrderDto>(
    new GetOrderRequest(orderId),
    ctx => { ctx.SetTimeout(TimeSpan.FromSeconds(5)); return ValueTask.CompletedTask; },
    cancellationToken: ct);
```

A failed request carries one of the error codes on `RequestErrorCodes` (`Timeout`, `Cancelled`,
`TransportUnavailable`, `Publish`, `Deserialize`, `Failure`), so a caller can branch on the reason:

```csharp
if (result.IsFailure && result.Error.Code == RequestErrorCodes.Timeout)
{
    // retry, or fall back
}
```

See [Messaging — Request/Reply](../messaging.md#configuring-the-request) for details.

### Publishing from a consumer

`IMessageContext` exposes `PublishAsync` with automatic correlation propagation
(`CorrelationId`, `ConversationId`, `InitiatorId` flow from the incoming context):

```csharp
await ctx.PublishAsync(new InventoryReserveRequested(ctx.Message.OrderId));
```

See [Messaging](../messaging.md#publishing-from-inside-a-consumer) for details.

### Replaying dead-lettered messages

`IDeadLetterReplayer` sends the messages of a queue's dead-letter queue to that queue again. The transport registers
it:

```csharp
var replayed = await replayer.ReplayAsync("orders", cancellationToken: ct);
```

See [Messaging](../messaging.md#replaying-dead-lettered-messages) for details.
