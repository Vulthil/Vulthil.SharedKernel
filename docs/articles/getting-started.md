# Getting Started

**Vulthil.SharedKernel** is a collection of NuGet packages that provide building blocks for .NET applications following Domain-Driven Design, CQRS, and clean architecture principles.

## Architecture Overview

The packages are organised into layers so you can adopt only what you need:

| Layer | Package | Purpose |
|---|---|---|
| Domain | `Vulthil.SharedKernel` | Entity, aggregate root, and domain event primitives |
| Domain | `Vulthil.Results` | Railway-oriented `Result<T>` for explicit error handling, and `Outcome<TValue, TError>` to list the errors in the type |
| Application | `Vulthil.SharedKernel.Application` | Commands, queries, handlers, and pipeline behaviors |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure` | EF Core `DbContext` registration, the unit of work, an optional base context, and outbox processing |
| Infrastructure | `Vulthil.SharedKernel.Outbox` | EF-free transactional outbox engine (relay, dispatchers, `IOutboxStore`) |
| Infrastructure | `Vulthil.SharedKernel.Outbox.EntityFrameworkCore` | EF Core implementation of the outbox engine |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure.Relational` | Shared relational support and the relational outbox store base |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure.Npgsql` | PostgreSQL provider integration (`UseNpgsql`) |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure.MySql` | MySQL provider integration (`UseMySql`) |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure.SqlServer` | SQL Server provider integration (`UseSqlServer`) |
| Infrastructure | `Vulthil.SharedKernel.Infrastructure.Cosmos` | Azure Cosmos DB provider integration (`UseCosmos`) |
| API | `Vulthil.SharedKernel.Api` | Minimal API endpoint conventions and `Result` and `Outcome` → HTTP mapping |
| API client | `Vulthil.SharedKernel.Http` | HTTP answer → `Result` and `Outcome` mapping for the callers of an API |
| Hosting | `Vulthil.Extensions.Hosting` | `IRestartableHostedService` marker and `RestartableBackgroundService` base for cleanly pausable hosted services |
| Hosting | `Vulthil.Extensions.Retention` | One retention sweep for any store that can delete entries older than a cutoff (opt-in outbox and inbox clean-up) |
| Messaging | `Vulthil.Messaging.Abstractions` | Transport-agnostic consumer and publisher contracts |
| Messaging | `Vulthil.Messaging` | Queue/consumer registration, hosted orchestration, and the transport SDK |
| Messaging | `Vulthil.Messaging.RabbitMq` | RabbitMQ transport implementation |
| Messaging | `Vulthil.Messaging.Outbox` | Transactional bus-publish outbox (captures publishes into the outbox) |
| Messaging | `Vulthil.Messaging.Inbox` | Idempotent-receiver consume filter for exactly/effectively-once processing |
| Messaging | `Vulthil.Messaging.Inbox.EntityFrameworkCore` | Shared EF Core inbox primitives |
| Messaging | `Vulthil.Messaging.Inbox.Relational` | Relational idempotency store (transactional exactly-once) |
| Messaging | `Vulthil.Messaging.Inbox.Cosmos` | Cosmos idempotency store (effectively-once) |
| Workflows | `Vulthil.Varig` | [Varig](https://github.com/Vulthil/Varig) workflows that commands and domain events start |
| Workflows | `Vulthil.Varig.Messaging` | Varig workflows that send and receive messages on the `Vulthil.Messaging` bus |
| Testing | `Vulthil.xUnit` | Base test classes, auto-mocking, and Testcontainers integration |
| Testing | `Vulthil.xUnit.Cosmos` | Cosmos DB emulator fixture for `Vulthil.xUnit` |
| Testing | `Vulthil.Messaging.TestHarness` | In-memory messaging test harness |
| Testing | `Vulthil.Extensions.Testing` | Framework-agnostic polling and HTTP response helpers (no xUnit dependency) |

## Minimal Example

Below is a condensed example showing the typical setup of a Web API project that uses the core packages:

```csharp
// Program.cs
var builder = WebApplication.CreateBuilder(args);

// Application layer – registers handlers, validators, and pipeline behaviors
builder.Services.AddApplication(options =>
{
    options.RegisterHandlerAssemblies(typeof(Program).Assembly);
    options.RegisterFluentValidationAssemblies(typeof(Program).Assembly);
    options.AddValidationPipelineBehavior();
});

// Infrastructure layer – EF Core context with outbox.
// AddDbContext is an extension on IHostApplicationBuilder; the provider
// extension (UseNpgsql) registers the EF Core context itself.
// AppDbContext implements ISaveOutboxMessages, which the outbox needs.
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default")
    .EnableOutboxProcessing());

// API layer – problem responses and endpoint discovery
builder.Services.AddProblemDetailsHandling();
builder.Services.AddEndpoints(typeof(Program).Assembly);

var app = builder.Build();
app.UseProblemDetailsHandling();
app.MapEndpoints();
app.Run();
```

## Samples

The repository's `samples` folder holds a small shop: three services and a front end that run together under one
Aspire AppHost (`samples/AppHost`). `samples/README.md` maps the package features to the sample files that show them.

- **Orders** – PostgreSQL and RabbitMQ: minimal API endpoints and an MVC controller, the CQRS pipeline, the
  transactional outbox and the relational inbox, consume and publish filters, HTTP clients for external services, a
  point-to-point send to the Shipments service, and a checkout saga on Varig.
- **Shipments** – MySQL and RabbitMQ: ordered processing with a partitioner, polymorphic consumers, request/reply,
  faults, configuration-driven topology, a restartable background service and a custom retention sweep.
- **Catalog** – Cosmos DB and RabbitMQ: the Cosmos outbox and inbox, and a module assembly registered with the
  per-assembly entry points.
- **Storefront** – a Blazor front end that calls the three services with their generated clients, which return a `Result`
  or an `Outcome`.

Each service has a test project that shows `Vulthil.xUnit`, the messaging test harness and `Vulthil.Extensions.Testing`.

## Next Steps

- [Result Pattern](result-pattern.md) – explicit success/failure handling with `Result` and `Outcome`
- [Domain Modeling](domain-modeling.md) – entities, aggregates, and events
- [CQRS & Pipeline Behaviors](cqrs-pipeline.md) – commands, queries, and cross-cutting concerns
- [Messaging](messaging.md) – asynchronous messaging with queues and consumers
- [Outbox Pattern](outbox-pattern.md) – reliable domain event delivery
- [Transactional Messaging](transactional-messaging.md) – outbox and inbox wired end-to-end
- [Testing](testing.md) – unit and integration testing infrastructure
