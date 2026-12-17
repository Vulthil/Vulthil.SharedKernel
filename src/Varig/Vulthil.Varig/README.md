# Vulthil.Varig

[![NuGet](https://img.shields.io/nuget/vpre/Vulthil.Varig)](https://www.nuget.org/packages/Vulthil.Varig)

Connects [Varig](https://github.com/Vulthil/Varig) durable workflows to a `Vulthil.SharedKernel` application. A command
handler starts a workflow with the unit of work's save, and a domain event can start a workflow or wake one that waits
for it. All of them run through the shared outbox, so a workflow sees only data that committed.

A preview: it follows Varig, which has no stable release yet.

## Install

`dotnet add package Vulthil.Varig --prerelease`

## Quick start

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default")
    .EnableOutboxProcessing());

builder.Services.AddVarig(varig => varig
    .AddWorkflow<OrderWorkflow>()
    .AddEvent<PaymentCaptured>(captured => captured.OrderId.ToString())
    .UseSharedKernel(kernel => kernel
        .StartOn<OrderPlaced, OrderWorkflow>(placed => placed.OrderId.ToString(), placed => new OrderInput(placed.OrderId))
        .WakeOn<PaymentCaptured>(captured => captured.PaymentId.ToString())));
```

In a command handler, `IWorkflowStarter.Start<TWorkflow>(workflowId, input)` adds the run to the outbox. The unit of
work's next save stores it with the command's changes, and the outbox relay creates the run after the commit.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
