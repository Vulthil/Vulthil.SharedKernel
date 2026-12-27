# Vulthil.SharedKernel.Infrastructure.SqlServer

Use `Vulthil.SharedKernel.Infrastructure.SqlServer` to wire a SQL Server-backed `DbContext` together with the SQL Server-tuned outbox store. It works with Azure SQL Database too.

## When to use

- SQL Server or Azure SQL is the underlying database for an application's primary `DbContext`
- Aspire-wired connection strings via `AddSqlServerDbContext`
- Outbox processing should use the SQL Server store (row-level locking via `WITH (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)`)

## Pattern

- Call `UseSqlServer("ConnectionStringKey")` on the database infrastructure configurator – it both registers the EF Core context and selects the SQL Server outbox store
- Call `modelBuilder.ApplySqlServerOutbox()` in `OnModelCreating` for the SQL Server-tuned outbox mapping: `nvarchar(max)` content and a filtered index over the pending rows. The relay needs this index to share the work, see [Several relays](#several-relays)
- Order between `UseSqlServer`, `EnableOutboxProcessing`, and `UseOutboxStore` does not matter; the configurator defers the underlying registrations until the full chain has executed, and the SQL Server outbox store is applied only as a default – a custom store selected via `UseOutboxStore` is always preserved
- The relay's locking fetch SQL is composed from the model's mapped identifiers, so custom outbox table or column names (a naming convention, `ToTable`, or `HasColumnName`) are supported
- The filter of the pending-message index names the mapped columns too. Through `UseSqlServer`, a model convention writes it from the final mapping, so `HasColumnName` renames can come before or after `ApplySqlServerOutbox`. A context registered another way gets the names mapped when `ApplySqlServerOutbox` runs, so put `HasColumnName` renames first. A filter you set on that index yourself is kept
- Retrying execution strategies are fully supported – the Aspire integration turns one on by default, and the outbox processor runs its transactional unit inside it (`Database.CreateExecutionStrategy().ExecuteAsync`), so there is no need to set `DisableRetry`
- The package brings EF Core 10. On .NET 11 the application can use EF Core 11 instead: reference `Microsoft.EntityFrameworkCore.SqlServer` 11, see [Choosing the EF Core version](vulthil-sharedkernel-infrastructure.md#choosing-the-ef-core-version)

## Usage

### Minimal registration

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseSqlServer("Default")
    .EnableOutboxProcessing());
```

### With SQL Server settings

`UseSqlServer` takes two optional delegates. `configureSettings` configures the Aspire settings
(`MicrosoftEntityFrameworkCoreSqlServerSettings`). `configureDbContextOptions` configures the
`DbContextOptionsBuilder`, for example to add interceptors or a naming convention:

```csharp
builder.AddDbContext<AppDbContext>(config => config
    .UseSqlServer(
        "Default",
        configureSettings: settings => settings.CommandTimeout = 30,
        configureDbContextOptions: options => options.AddInterceptors(new AuditInterceptor()))
    .EnableOutboxProcessing(o =>
    {
        o.BatchSize = 50;
        o.MaxRetries = 5;
    }));
```

### The outbox mapping

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ApplySqlServerOutbox();
}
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
until its batch commits, and the other relays skip those rows and claim the next ones. This works the same with
`READ_COMMITTED_SNAPSHOT` on (the Azure SQL default) and off (the SQL Server default).

SQL Server locks each row that it reads for the claim, not only the rows that it returns. With the index of
`ApplySqlServerOutbox` it reads only the rows of the batch. Without the index it reads and locks every pending row, so
one relay holds them all and the others get nothing until it commits. No message is relayed twice, but the relays
cannot share the work.

A [replay of dead-lettered messages](../outbox-pattern.md#replaying-dead-lettered-messages) resets one row per
statement, so it does not wait for the rows that a running relay holds.

Do not run the relay under the `SERIALIZABLE` isolation level: SQL Server refuses `READPAST` there.

## Errors in a relayed handler

When a handler fails, the relay rolls the transaction back to the savepoint it set before the handler ran, and goes on
with the next message (see [Dispatch scope](../outbox-pattern.md#dispatch-scope)). On SQL Server some errors in a
handler's statement end the whole transaction, and no savepoint survives that: a failed conversion, a deadlock, and any
error after `SET XACT_ABORT ON`. The work of the messages before it in the batch is then gone too. In that case:

- No message of the batch is marked as processed, so nothing is lost
- Only the failed message gets the error and one more retry, and it is dead-lettered at `MaxRetries` as usual
- The relay cycle logs an error, waits for its back-off, and relays the other messages again

Keep `MultipleActiveResultSets` off in the connection string of an outbox-enabled context (off is the default). EF Core
does not use savepoints when it is on, so the relay cannot undo what a failed handler saved.

## Order of messages

The relay dispatches in `(OccurredOnUtc, Id)` order. Rows with exactly the same `OccurredOnUtc` have a fixed order
between them, but it is not the order of their creation: SQL Server compares the last bytes of a `uniqueidentifier`
first, and those bytes are random in a version-7 `Id`. Every captured message gets its own timestamp with a precision of
100 nanoseconds, so equal timestamps are rare.

## The inbox on SQL Server

`AddRelationalInbox<T>()` and `ApplyRelationalInbox()` work on SQL Server without extra setup. The default collation of
SQL Server ignores the case of letters and spaces at the end, so it takes the message ids `order-Ab1` and `order-aB1`
for the same message and skips the second one. The default ids of the framework are GUIDs and are not affected. When
your ids differ only in case, give the key a binary collation:

```csharp
modelBuilder.ApplyRelationalInbox();
modelBuilder.Entity<InboxMessage>()
    .Property(message => message.MessageId)
    .UseCollation("Latin1_General_100_BIN2");
```
