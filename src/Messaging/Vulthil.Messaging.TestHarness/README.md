# Vulthil.Messaging.TestHarness

[![NuGet](https://img.shields.io/nuget/v/Vulthil.Messaging.TestHarness)](https://www.nuget.org/packages/Vulthil.Messaging.TestHarness)

An in-memory messaging transport for tests: runs your consumers with no broker and captures produced and
consumed messages for assertion.

## Install

`dotnet add package Vulthil.Messaging.TestHarness`

## Quick start

```csharp
builder.AddMessaging(messaging =>
{
    messaging.ConfigureQueue("orders", q => q.AddConsumer<OrderCreatedConsumer>());
    messaging.UseTestHarness(); // in place of a broker transport
});

var harness = host.Services.GetRequiredService<ITestHarness>();
harness.Published<OrderCreatedEvent>().ShouldHaveSingleItem();
harness.Consumed<OrderCreatedEvent>().ShouldHaveSingleItem();
```

For an integration test that keeps the production composition, swap the transport instead:
`services.ReplaceTransportWithTestHarness()`.

A message with a delivery time waits for the registered `TimeProvider`. Move a fake clock, then await
`harness.WaitForDueMessagesAsync()` before the assertions.

The harness also registers an `IDeadLetterReplayer`, so a test can replay a message that failed for good.

`ITestHarness` is a singleton per host. `Vulthil.xUnit` resets it after each test (captured messages, dead-lettered
messages, messages with a delivery time and stubs) — see the "Resetting between tests" section of the testing article
linked below.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
