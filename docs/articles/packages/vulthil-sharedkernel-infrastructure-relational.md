# Vulthil.SharedKernel.Infrastructure.Relational

Use `Vulthil.SharedKernel.Infrastructure.Relational` as the shared base for relational EF Core providers: it holds the relational outbox store base class, the commit-time relay trigger, and the `MigrateAsync` startup helper.

## When to use

- Building a provider-specific package that should reuse a common outbox implementation
- Applying pending EF Core migrations from application startup

## Pattern

- Pull this package in transitively via the provider package (`Vulthil.SharedKernel.Infrastructure.Npgsql`, `…MySql`, `…SqlServer`); it is rarely referenced directly from application code
- Derive provider-specific outbox stores from `RelationalOutboxStore<TContext>`; pass your dialect's row-locking clause to `FetchMessagesWithRowLockAsync`, or write the statement in your dialect with `FetchMessagesWithSqlAsync`
- Apply migrations during startup rather than at build time so deployments stay reproducible

## Usage

### Applying migrations on startup

```csharp
var app = builder.Build();

// IHost overload – use from Program.cs after Build()
await app.MigrateAsync<AppDbContext>();

app.MapEndpoints();
app.Run();
```

`MigrateAsync` checks for pending migrations and only invokes `Database.MigrateAsync()` when at least one is pending, so it is safe to call on every startup.

### Reusing the relational outbox store

Provider packages wire `RelationalOutboxStore<TContext>` (or a subclass of it) automatically through their own `Use*` extension. The base class records relay outcomes with set-based `ExecuteUpdate` calls, deletes retention batches by key, and runs each relay unit inside a transaction — through the context's `IUnitOfWork` when `TContext` implements it, and on the context's database otherwise — because without a transaction provider row-locking such as `FOR UPDATE SKIP LOCKED` would release immediately after the fetch and concurrent relay instances could double-dispatch.

If you are authoring a new provider, inherit from `RelationalOutboxStore<TContext>` and override the fetch. `FetchMessagesWithRowLockAsync` composes the `SELECT … ORDER BY … LIMIT` statement from the model's mapped table and column names (so renamed identifiers keep working) and appends the row-locking clause you pass — this is exactly what the Npgsql and MySQL stores do:

```csharp
public sealed class MyProviderOutboxStore<TContext>(TContext dbContext, TimeProvider timeProvider)
    : RelationalOutboxStore<TContext>(dbContext, timeProvider)
    where TContext : DbContext
{
    protected override Task<IReadOnlyList<OutboxMessageData>> FetchMessagesAsync(
        int batchSize, int maxRetries, CancellationToken cancellationToken) =>
        FetchMessagesWithRowLockAsync("FOR UPDATE SKIP LOCKED", batchSize, maxRetries, cancellationToken);
}
```

A dialect that writes its lock or its row limit in another place uses `FetchMessagesWithSqlAsync` instead. It gives you the mapped names, the filter for pending rows, and the order as an `OutboxFetchSql`, and you put them into your own `SELECT`. The SQL Server store does this:

```csharp
protected override Task<IReadOnlyList<OutboxMessageData>> FetchMessagesAsync(
    int batchSize, int maxRetries, CancellationToken cancellationToken) =>
    FetchMessagesWithSqlAsync(
        sql => $"""
            SELECT TOP ({sql.BatchSize}) * FROM {sql.Table} WITH (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
            WHERE {sql.PendingFilter}
            ORDER BY {sql.OrderBy}
            """,
        batchSize, maxRetries, cancellationToken);
```

### Commit-time relay trigger

`AddRelationalOutboxCommitTrigger()` registers a transaction interceptor (`OutboxCommitInterceptor`) that reports every transaction's start and outcome to `OutboxRelayWakeup`. A commit wakes the outbox relay once when the transaction saved outbox rows, so captured messages relay promptly instead of waiting for the next poll; a commit that saved none, such as the relay's own batch, never wakes it. Provider `Use*` extensions register it automatically when outbox processing is enabled; a custom relational provider calls it itself.
