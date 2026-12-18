# Vulthil.Varig.Messaging

[![NuGet](https://img.shields.io/nuget/vpre/Vulthil.Varig.Messaging)](https://www.nuget.org/packages/Vulthil.Varig.Messaging)

Runs [Varig](https://github.com/Vulthil/Varig) durable workflows on the `Vulthil.Messaging` bus. The messages that a
workflow sends leave Varig's outbox through the application's `Vulthil.Messaging` transport, and a consumer gives the
events that a queue receives to the workflows that wait for them.

A preview: it follows Varig, which has no stable release yet.

## Install

`dotnet add package Vulthil.Varig.Messaging --prerelease`

## Quick start

```csharp
builder.AddMessaging(messaging =>
{
    messaging.UseRabbitMq();
    messaging.ConfigureQueue("orders-workflows", queue => queue.AddWorkflowEvent<PaymentReceived>());
});

builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddMessage<ShipOrder>()
    .AddEvent<PaymentReceived>(payment => payment.OrderId.ToString())
    .UseVulthilMessaging(bus => bus.SendTo<ShipOrder>(new Uri("queue:shipping"))));
```

- A message is published, or sent to the endpoint that `SendTo` sets, with Varig's message id `{WorkflowId}:{Name}`.
- A store failure is tried again, 10 times by default; a malformed event fails at once.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
