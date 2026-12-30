# Vulthil.SharedKernel.Infrastructure

Use `Vulthil.SharedKernel.Infrastructure` for persistence and outbox integration. It hosts the outbox engine
(factored into [`Vulthil.SharedKernel.Outbox`](vulthil-sharedkernel-outbox.md)) and adds the DI wiring
(`AddDbContext`, `EnableOutboxProcessing`) and an optional `DbContext` base.

## When to use

- EF Core `DbContext` setup and an ensure-created helper
- A unit of work over one or more contexts
- Outbox persistence and background processing

## Pattern

- Keep persistence mapping in infrastructure only
- Publish domain events through outbox for reliability
- Register infrastructure via composition-root extension methods

## Usage

### Defining a DbContext

A context needs no base class. With outbox processing, it implements `ISaveOutboxMessages`:

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), ISaveOutboxMessages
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

`AddDbContext` gives the host an `IUnitOfWork` that runs on the context. The package also has an optional
`BaseDbContext`, which implements `ISaveOutboxMessages` and `IUnitOfWork` itself. It puts the `OutboxMessage` entity
into the model of every context derived from it, so a derived context without the outbox removes it with
`modelBuilder.Ignore<OutboxMessage>()`.

### Registration with outbox processing

`AddDbContext` is an extension on `IHostApplicationBuilder`. The provider extension (e.g. `UseNpgsql`, in `Vulthil.SharedKernel.Infrastructure.Npgsql`) handles the EF Core registration, so chain it directly on the configurator:

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default")
    .EnableOutboxProcessing(o =>
    {
        o.BatchSize = 10;
        o.MaxRetries = 3;
    }));
```

`UseOutboxStore<TStore>()` selects a custom `IOutboxStore`. The provider extensions propose theirs through
`UseDefaultOutboxStore<TStore>()`, which only applies when nothing was selected, so the explicit selection wins in
any order. The full outbox-plus-inbox wiring is in [Transactional Messaging](../transactional-messaging.md).

Only one outbox-enabled `DbContext` is supported per host: the relay and retention background services resolve a
single `IOutboxStore`, so a second `EnableOutboxProcessing()` call (on a different `DbContext`) throws an
`InvalidOperationException` at startup instead of silently leaving the first context's messages unrelayed.

### Choosing the EF Core version

The packages bring EF Core 10 on .NET 10 and on .NET 11. On .NET 11 an application can use EF Core 11 instead: it
references the EF Core 11 version of its database provider, and the packages then run on EF Core 11 too. The inbox
packages and `Vulthil.xUnit` run on both versions as well.

| Package | Reference for EF Core 11 |
| --- | --- |
| `Vulthil.SharedKernel.Infrastructure.Npgsql` | `Npgsql.EntityFrameworkCore.PostgreSQL` 11 |
| `Vulthil.SharedKernel.Infrastructure.MySql` | `Microting.EntityFrameworkCore.MySql` 11 |
| `Vulthil.SharedKernel.Infrastructure.SqlServer` | `Microsoft.EntityFrameworkCore.SqlServer` 11 |
| `Vulthil.SharedKernel.Infrastructure.Cosmos` | `Microsoft.EntityFrameworkCore.Cosmos` 11 |

```xml
<PackageReference Include="Vulthil.SharedKernel.Infrastructure.Npgsql" Version="..." />
<PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="11.0.0" />
```

- Keep every EF Core package of the application on the same major, `Microsoft.EntityFrameworkCore.Design` too. With
  only `Microsoft.EntityFrameworkCore.Design` 11, the provider stays on EF Core 10 and fails at run time. For Npgsql
  and MySQL, NuGet reports this with the warning `NU1608`.
- EF Core 11 needs .NET 11, so an application on .NET 10 stays on EF Core 10.
- EF Core 11 has breaking changes of its own, for example for Cosmos DB. Read
  [Breaking changes in EF Core 11](https://learn.microsoft.com/ef/core/what-is-new/ef-core-11.0/breaking-changes)
  before you change.

### Several DbContexts

Each context registered with `AddDbContext` is part of the host's `IUnitOfWork`. With one context, `IUnitOfWork` is
a unit of work that runs on that context, or the context itself when it implements `IUnitOfWork`. With several,
`IUnitOfWork` spans all of them, so transactional commands and transactional consumers open a transaction on every
context:

- `SaveChangesAsync` saves every context, and the contexts commit one by one: in registration order, with the
  outbox-enabled context last. A failed commit can leave a saved change without its message, but never a message for
  a change that was not saved.
- A commit is atomic per context only. When a commit fails after another context committed, the committed changes
  stay saved, the rest is rolled back, and `ExecuteInTransactionAsync` throws an `InvalidOperationException` instead
  of retrying, because a retry would repeat the committed changes.
- Retries follow the execution strategy of the first registered context. With two kinds of database, a transient
  fault of the second kind is not retried.
- A rollback clears the change tracker of every context that the unit opened a transaction on. A context that was
  already in a transaction keeps its tracked changes, because the owner of that transaction decides about them.
- A context whose provider has no transactions (for example Cosmos DB) stays out of the transaction: its saves are
  not rolled back with the others, and it keeps its tracked changes, so a later save can still write them.
- Every transactional unit opens a transaction, and a connection, on every context, even when it uses only one.

To use another unit of work instead, register `IUnitOfWork` yourself after the `AddDbContext` calls. For example,
with a context that implements `IUnitOfWork`:
`services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<OrdersDbContext>())`.

### Database initialization

```csharp
// Create the database and schema when they do not exist (for development and testing)
await app.EnsureCreatedAsync<AppDbContext>();
```

To apply migrations on startup, use `MigrateAsync<TDbContext>()` from
[`Vulthil.SharedKernel.Infrastructure.Relational`](vulthil-sharedkernel-infrastructure-relational.md#applying-migrations-on-startup).
The Npgsql, MySQL, and SQL Server packages bring it in.
