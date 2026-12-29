# Vulthil.SharedKernel.Infrastructure.Npgsql

Use `Vulthil.SharedKernel.Infrastructure.Npgsql` to wire a PostgreSQL-backed `DbContext` together with the PostgreSQL-tuned outbox store.

## When to use

- PostgreSQL is the underlying database for an application's primary `DbContext`
- Aspire-wired connection strings via `AddNpgsqlDbContext`
- Outbox processing should use the PostgreSQL store (row-level locking via `FOR UPDATE SKIP LOCKED`)

## Pattern

- Call `UseNpgsql("ConnectionStringKey")` on the database infrastructure configurator – it both registers the EF Core context and selects the Npgsql outbox store
- Order between `UseNpgsql`, `EnableOutboxProcessing`, and `UseOutboxStore` does not matter; the configurator defers the underlying registrations until the full chain has executed, and the Npgsql outbox store is applied only as a default – a custom store selected via `UseOutboxStore` is always preserved
- The relay's locking fetch SQL is composed from the model's mapped identifiers, so custom outbox table or column names (a naming convention such as `UseSnakeCaseNamingConvention`, `ToTable`, or `HasColumnName`) are supported. Each batch is fetched in `(OccurredOnUtc, Id)` order; see [Outbox Pattern](../outbox-pattern.md#how-it-works) for what can change the order of delivery
- The filter of the pending-message index that `ApplyNpgsqlOutbox` adds names the mapped columns too. Through `UseNpgsql`, a model convention writes it from the final mapping, so `HasColumnName` renames can come before or after `ApplyNpgsqlOutbox`. A context registered another way gets the names mapped when `ApplyNpgsqlOutbox` runs (a naming convention has renamed them by then), so put `HasColumnName` renames first. A filter you set on that index yourself is kept
- Retrying execution strategies are fully supported – the outbox processor runs its transactional unit inside the context's execution strategy (`Database.CreateExecutionStrategy().ExecuteAsync`), so there is no need to force `DisableRetry`
- The package brings EF Core 10. On .NET 11 the application can use EF Core 11 instead: reference `Npgsql.EntityFrameworkCore.PostgreSQL` 11, see [Choosing the EF Core version](vulthil-sharedkernel-infrastructure.md#choosing-the-ef-core-version)

## Usage

### Minimal registration

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default")
    .EnableOutboxProcessing());
```

### With Npgsql settings

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default", settings =>
    {
        settings.CommandTimeout = 30;
        // A retrying execution strategy is fine; the outbox runs inside the execution strategy.
    })
    .EnableOutboxProcessing(o =>
    {
        o.BatchSize = 50;
        o.MaxRetries = 5;
    }));
```

### With a naming convention

```csharp
// UseSnakeCaseNamingConvention comes from the EFCore.NamingConventions package.
builder.AddDbContext<AppDbContext>(config => config
    .UseNpgsql("Default", configureDbContextOptions: options => options.UseSnakeCaseNamingConvention())
    .EnableOutboxProcessing());
```

### Applying migrations on startup

`Vulthil.SharedKernel.Infrastructure.Relational` (pulled in transitively) exposes `MigrateAsync`:

```csharp
var app = builder.Build();
await app.MigrateAsync<AppDbContext>();
app.Run();
```
