# Vulthil.SharedKernel.Infrastructure.MySql

Use `Vulthil.SharedKernel.Infrastructure.MySql` to wire a MySQL-backed `DbContext` together with the MySQL-tuned outbox store.

## When to use

- MySQL is the underlying database for an application's primary `DbContext`
- Outbox processing should use the MySQL store (row-level locking via `FOR UPDATE SKIP LOCKED`)

## Pattern

- Call `UseMySql("ConnectionStringKey")` on the database infrastructure configurator – it registers a pooled EF Core context for the named connection string, selects the MySQL outbox store, and (when outbox processing is enabled) wires the commit-time relay trigger
- Call `modelBuilder.ApplyMySqlOutbox()` in `OnModelCreating` for the MySQL-tuned outbox mapping: `longtext` content, a composite pending-message index (MySQL has no filtered indexes), and a `Type` column with no length limit, because it stores the message type's full name, which includes the full assembly name of every generic type argument
- Order between `UseMySql`, `EnableOutboxProcessing`, and `UseOutboxStore` does not matter; the configurator defers the underlying registrations until the full chain has executed, and the MySQL outbox store is applied only as a default – a custom store selected via `UseOutboxStore` is always preserved
- The relay's locking fetch SQL is composed from the model's mapped identifiers, so custom outbox table or column names (a naming convention, `ToTable`, or `HasColumnName`) are supported. Each batch is fetched in `(OccurredOnUtc, Id)` order; see [Outbox Pattern](../outbox-pattern.md#how-it-works) for what can change the order of delivery
- Retrying execution strategies are fully supported – the outbox processor runs its transactional unit inside the context's execution strategy (`Database.CreateExecutionStrategy().ExecuteAsync`)
- The package brings EF Core 10. On .NET 11 the application can use EF Core 11 instead: reference `Microting.EntityFrameworkCore.MySql` 11, see [Choosing the EF Core version](vulthil-sharedkernel-infrastructure.md#choosing-the-ef-core-version)

## Provider

The MySQL EF Core provider is [`Microting.EntityFrameworkCore.MySql`](https://www.nuget.org/packages/Microting.EntityFrameworkCore.MySql), registered directly.

`ServerVersion.AutoDetect` reads the MySQL server version from the database when the first context is created, so the database must be reachable then. With `MigrateAsync` on startup, that is before the host starts.

## Usage

### Registration

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseMySql("Default")
    .EnableOutboxProcessing(o =>
    {
        o.BatchSize = 25;
        o.MaxRetries = 3;
    }));
```

### Configuring the provider

`UseMySql` takes two optional delegates. `configureMySql` configures the MySQL provider options
(`MySqlDbContextOptionsBuilder`). `configureDbContextOptions` configures the `DbContextOptionsBuilder`, for example to
add interceptors or a naming convention; it runs after the MySQL provider is selected:

```csharp
config.UseMySql(
    "Default",
    configureMySql: mySql => mySql.CommandTimeout(30),
    configureDbContextOptions: options => options.AddInterceptors(new AuditInterceptor()));
```

### Applying migrations on startup

`Vulthil.SharedKernel.Infrastructure.Relational` (pulled in transitively) exposes `MigrateAsync`:

```csharp
var app = builder.Build();
await app.MigrateAsync<AppDbContext>();
app.Run();
```

## Several relays

Several instances of a service can relay from one outbox table at the same time. Each relay locks the rows it claims
until its batch commits, and the other relays skip those rows and claim the next ones.

This needs the index of `ApplyMySqlOutbox`. Without it, MySQL reads and locks every pending row, so one relay holds them
all and the others get nothing until it commits. With the default isolation level (`REPEATABLE READ`), a transaction that
writes an outbox row then also waits for that commit.

## Errors in a relayed handler

When a handler fails, the relay rolls the transaction back to the savepoint it set before the handler ran, and goes on
with the next message (see [Dispatch scope](../outbox-pattern.md#dispatch-scope)). MySQL has two lock errors, and they
act differently:

- **Deadlock** (error 1213): InnoDB rolls back the whole transaction, and no savepoint survives that. The relay stops
  the batch, marks no message as processed, and counts a retry only for the failed message (see
  [Errors that end the relay transaction](../outbox-pattern.md#errors-that-end-the-relay-transaction))
- **Lock wait timeout** (error 1205): InnoDB rolls back only the statement, so the batch goes on like after any other
  error. With the server option `innodb_rollback_on_timeout` on (off is the default), it rolls back the whole
  transaction, and the relay acts as after a deadlock

## The inbox on MySQL

`AddRelationalInbox<T>()` and `ApplyRelationalInbox()` work on MySQL without extra setup. The default collation of MySQL 8
(`utf8mb4_0900_ai_ci`) ignores the case and the accents of letters, so it takes the message ids `order-Ab1` and
`order-aB1` for the same message, and the inbox skips the second one. The default ids of the framework are GUIDs and are
not affected. When your ids differ only in case or in accents, give the key a binary collation:

```csharp
modelBuilder.ApplyRelationalInbox();
modelBuilder.Entity<InboxMessage>()
    .Property(message => message.MessageId)
    .UseCollation("utf8mb4_0900_bin");
```
