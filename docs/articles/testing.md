# Testing

`Vulthil.xUnit` and the companion testing packages provide reusable base classes and infrastructure for unit and integration tests.

## Packages

| Package | Purpose |
|---|---|
| `Vulthil.xUnit` | Base test classes, auto-mocking, `WebApplicationFactory` support, and Testcontainers integration |
| `Vulthil.xUnit.Cosmos` | Azure Cosmos DB emulator fixture with a database per test class |
| `Vulthil.Messaging.TestHarness` | In-memory messaging transport for asserting published/consumed messages |
| `Vulthil.Extensions.Testing` | Framework-agnostic helpers — `Result`-based polling, HTTP response deserialization and the `IResettableTestState` contract; no xUnit dependency |

## Unit Tests

### BaseUnitTestCase

`BaseUnitTestCase` provides an `AutoMocker` instance and a `CancellationToken` scoped to the test:

```csharp
public sealed class CreateUserCommandHandlerTests : BaseUnitTestCase
{
    private readonly Lazy<CreateUserCommandHandler> Target;

    public CreateUserCommandHandlerTests()
    {
        Target = new(() => CreateInstance<CreateUserCommandHandler>());
    }

    [Fact]
    public async Task HandleAsync_CreatesUser()
    {
        // Arrange
        var command = new CreateUserCommand("user@example.com");

        // Act
        var result = await Target.Value.HandleAsync(command, CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
    }
}
```

### BaseUnitTestCase&lt;TTarget&gt;

When the system-under-test type is accessible, use the generic variant which lazily creates the target for you. The `Target` property unwraps the underlying `Lazy<TTarget>` so you access it directly:

```csharp
public sealed class OrderServiceTests : BaseUnitTestCase<OrderService>
{
    [Fact]
    public async Task PlaceOrder_ReturnsSuccess()
    {
        var result = await Target.PlaceOrderAsync(new PlaceOrderRequest(), CancellationToken);
        Assert.True(result.IsSuccess);
    }
}
```

### Mocking Dependencies

```csharp
// Retrieve a mock
var repoMock = GetMock<IUserRepository>();
repoMock.Setup(r => r.GetByIdAsync(It.IsAny<UserId>(), It.IsAny<CancellationToken>()))
    .ReturnsAsync(user);

// Provide an explicit instance
Use<IOptions<AppSettings>>(Options.Create(new AppSettings { MaxRetries = 3 }));

// Use a real implementation instead of an auto-generated mock, with its own dependencies still auto-mocked
UseReal<OrderPricingCalculator>();
UseRealFor<IOrderPricingCalculator, OrderPricingCalculator>();
```

`UseReal`/`UseRealFor` register the real type lazily — it is constructed the first time it is resolved (directly, or
as another created instance's dependency), so a dependency registered afterward but before that first resolution is
still picked up. Every disposable instance the auto-mocker holds — an explicit `Use()` instance, a `UseReal`/
`UseRealFor` instance once resolved, or an auto-generated dependency mock — is disposed automatically after each
test; only a synchronous `IDisposable` is covered, so an `IAsyncDisposable`-only registration needs an override of
`DisposeAsyncCore()` to dispose it explicitly. The `BaseUnitTestCase<TTarget>` variant's `Target`, once created, is
disposed too, through `IAsyncDisposable` when it implements it and otherwise through `IDisposable`, and always before
the auto-mocker's own instances.

## Integration Tests

### BaseIntegrationTestCase

`BaseIntegrationTestCase<TEntryPoint>` boots a real `WebApplicationFactory` backed by test containers. It builds on
`BaseUnitTestCase`, so the cancellation token, the `InitializeAsyncCore()`/`DisposeAsyncCore()` hooks and the auto-mocker vocabulary
(`Use`, `GetMock`, `UseReal`) are the same in both kinds of test. The factory is supplied as the xUnit fixture, so its
scope (its own database and virtual host) is set up once for the class and shared across the tests in it. The
containers themselves belong to the assembly's `ContainerHost` and start at most once per test run:

```csharp
public sealed class UsersEndpointTests(AppWebFactory factory)
    : BaseIntegrationTestCase<Program>(factory), IClassFixture<AppWebFactory>
{
    [Fact]
    public async Task CreateUser_Returns201()
    {
        var response = await Client.PostAsJsonAsync("/users", new { Email = "a@b.com" }, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }
}
```

Use `IClassFixture<AppWebFactory>` so each test class gets its own factory and, through the factory's
[`ContainerHost`](#sharing-containers-across-the-assembly-containerhost), its own isolated scope inside the shared
containers. Tests within a class share the factory's single test host and reset state between runs.

Key features:

- **Scoped services** – `ScopedServices` gives you a fresh DI scope per test.
- **Mocking an application service** – register a double on the test case before the first use of `Factory`,
  `Client` or `ScopedServices` — `GetMock<IWeatherClient>()`, `Use<IWeatherClient>(stub)` or `UseReal<...>()` — and
  the test runs on a per-test copy of the host with that service replaced. Register under the type the application
  resolves (`Use<IWeatherClient>(stub)`, not `Use(stub)`). A test that registers nothing runs on the shared host;
  registering after the host is built throws, so a test never silently runs against the real service. A mock that many
  tests of the class need is faster as a [shared mock](#shared-mocks), and outbound HTTP
  has its own mock, see [below](#mocking-outbound-http-dependencies). The per-test host uses the class's databases and
  virtual hosts, so while it runs, the shared host pauses its restartable hosted services (see the reset below) and
  resumes them after the test: the two hosts never compete for the same queue or the same database rows.
- **Automatic database reset** – the database is reset with Respawn after each test, so tests sharing a factory
  start from a clean state. A database fixture can [keep tables with fixed data](#keeping-tables-with-fixed-data).
  Hosted services implementing `IRestartableHostedService` (from
  `Vulthil.Extensions.Hosting`) on every live host of the class are stopped around the reset and restarted afterwards,
  so a database-polling relay such as the outbox background service never contends with it, and the message consumers
  stop consuming until the reset is done. Any other hosted service keeps running, unless the factory
  [pauses it too](#pausing-other-hosted-services). Only the newest live host runs those services at any time: a per-test host
  pauses the hosts built before it until it stops or fails to start. Every stop, reset and restart step is bounded by
  its own 30-second timeout rather than the test's cancellation token (a database fixture can set
  [a longer time](#a-longer-time-for-the-reset) for its reset), a failing step never skips the remaining ones,
  and all failures are reported together — a test that timed out still leaves a clean fixture for the next one.
- **Test double reset** – a test double that keeps state in the host's services, such as the
  [messaging test harness](#messaging-test-harness), is reset after each test in the same pause when it implements
  `IResettableTestState`. See [Resetting your own test doubles](#resetting-your-own-test-doubles).
- **Log capture** – application logs are routed to the currently running test automatically (via `TestContext`). The
  `ITestOutputHelper` constructor parameter is for writing test output directly.
- **One host per class** – all tests in a class run against the fixture's test host. Override `CreateFactory()`
  (e.g. `FactoryFixture.WithWebHostBuilder(...)`) when a class needs other per-test host configuration; call
  `ConfigureTestCaseServices` from that builder's `ConfigureTestServices` to keep the registered doubles. Derived
  factories are disposed after each test.

### Test Containers

`Vulthil.xUnit` ships fixture base classes (in the `Vulthil.xUnit.Fixtures` namespace) that wrap [Testcontainers](https://testcontainers.com/) containers so you can spin up databases, message brokers, and other dependencies as Docker containers. There are three levels, depending on what the container needs to expose:

- `TestContainerFixture<TBuilderEntity, TContainerEntity>` – a plain container with a managed lifecycle (`ITestContainer`).
- `TestContainerFixtureWithConnectionString<TBuilderEntity, TContainerEntity>` – adds a connection string that is injected into the host's configuration under `ConnectionStrings:{ConnectionStringKey}` (`ITestContainerWithConnectionString`). Give `ConnectionStringKey` the bare name (e.g. `"AppDb"`); the factory adds the `ConnectionStrings:` prefix. Every container a factory consumes needs its own key: when two consumed containers use the same key (compared case-insensitively, like configuration keys), the factory's `InitializeAsync` throws instead of letting one connection string overwrite the other.
- `TestDatabaseContainerFixture<TDbContext, TBuilderEntity, TContainerEntity>` – gives each scope its own database (an `ITestDatabaseContainer` view), which gets EF Core migrations and a Respawn-based data reset between tests.

None of them needs constructor arguments. Pass an `IMessageSink` to route Testcontainers' own log output somewhere
specific; without one it is forwarded to xUnit's diagnostic messages (visible with `diagnosticMessages` enabled).

A database fixture overrides `Configure()` to build the container and supplies the Respawn `DbAdapter`, the ADO.NET `DbProviderFactory`, and the configuration key its connection string is bound to:

```csharp
internal sealed class PostgresTestContainer
    : TestDatabaseContainerFixture<AppDbContext, PostgreSqlBuilder, PostgreSqlContainer>
{
    private readonly PostgreSqlBuilder _builder = new PostgreSqlBuilder("postgres:18.1")
        .WithPassword("app");

    protected override PostgreSqlBuilder Configure() => _builder;

    protected override IDbAdapter DbAdapter => Respawn.DbAdapter.Postgres;
    public override DbProviderFactory DbProviderFactory => NpgsqlFactory.Instance;
    public override string ConnectionStringKey => "AppDb";
}
```

A message broker uses `RabbitMqTestContainerFixture` (which adds virtual-host-per-scope isolation); any other non-database dependency uses `TestContainerFixtureWithConnectionString` directly. Both just provide the container configuration and connection string:

```csharp
public sealed class RabbitMqTestContainer
    : RabbitMqTestContainerFixture<RabbitMqBuilder, RabbitMqContainer>
{
    private readonly RabbitMqBuilder _builder = new RabbitMqBuilder("rabbitmq:4-management")
        .WithUsername("guest")
        .WithPassword("guest");

    protected override RabbitMqBuilder Configure() => _builder;

    public override string ConnectionStringKey => "RabbitMq";
    public override string ConnectionString => Container.GetConnectionString();
}
```

Containers are registered once on a [`ContainerHost`](#sharing-containers-across-the-assembly-containerhost) and consumed by every factory in the assembly through an isolated per-class scope. Database containers are migrated during host startup and reset with Respawn between tests.

### WebApplicationFactory

`BaseWebApplicationFactory<TEntryPoint>` consumes the containers of a `ContainerHost` and serves as the xUnit fixture, so a single derived class acts as both the factory and the fixture. It injects the connection strings of the containers it consumes into the host and ensures EF Core migrations run during host startup:

```csharp
public sealed class AppWebFactory(AppContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
{
    // ConfigureWebHost is sealed; override ConfigureCustomWebHost for extra host setup.
    protected override void ConfigureCustomWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // Replace real services with test doubles for every test in the class
        });
    }
}
```

Migrations run from a startup initializer placed at the front of the host's hosted-service list, so the schema exists **before the application's own background services start** (e.g. an outbox processor that polls the database immediately). It applies only migrations that are still pending and tolerates a concurrent migrator, so an application that already migrates itself on startup (for example `app.MigrateAsync<AppDbContext>()` in `Program.cs`) keeps ownership — the factory sees the schema is up to date and does nothing. Apps that don't self-migrate get migrated by the factory automatically. No test-only environment or production-code changes are required.

### Sharing containers across the assembly (ContainerHost)

Containers are registered **once**, on an assembly-level `ContainerHost` fixture, and every factory consumes them through a per-factory **scope** — so twenty test classes share one PostgreSQL server and one broker instead of starting twenty of each:

```csharp
// An assembly attribute comes before every type in its file.
[assembly: AssemblyFixture<AppContainerHost>]

public sealed class AppContainerHost : ContainerHost
{
    protected override void ConfigureContainers()
    {
        AddContainer<PostgresTestContainer>();
        AddContainer<RabbitMqTestContainer>();
    }
}

// The factory consumes every container registered on the host.
public sealed class AppWebFactory(AppContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost);
```

Every container on the host is consumed automatically, so containers are managed in one place. Each factory instance (one per test class with `IClassFixture`) gets its own **scope** inside the shared containers, so parallel test classes never see each other's state. Scoping is built into the fixture base classes; a consumer only derives thin container wrappers:

- `TestDatabaseContainerFixture` creates a uniquely named database per scope on the shared server, migrates it during host startup, resets it with Respawn between tests, and drops it (best-effort) when the class finishes. The reset covers the scope's own database only, also on MySQL, where every database of the server is a schema in one information schema. Database DDL is engine-aware through the fixture's `DbAdapter` (PostgreSQL drops use `WITH (FORCE)`, SQL Server switches to single-user); `BuildScopedConnectionString`, `CreateDatabaseAsync`, and `DropDatabaseAsync` are overridable for exotic engines.
- `RabbitMqTestContainerFixture` creates a **virtual host** per scope on the shared broker (via `rabbitmqctl` inside the container), so parallel classes never see each other's exchanges, queues, or messages.
- `CosmosTestContainerFixture` (in the `Vulthil.xUnit.Cosmos` package) starts one Cosmos emulator and gives each scope its own **emulator database**, recreated between tests. It provisions and resets each database through your `DbContext` resolved from the test host's DI container — so a context whose constructor takes more than its options just works — while a bare `DbContext` is used only to probe the emulator for readiness and to drop a scope's database on teardown. Each scope's connection string names its database (`Database=<scope database>`), as the connection string of an Aspire Cosmos DB database resource does, so a host that registers its context with `UseCosmos` (Aspire's `AddCosmosDbContext`) starts against it. When the host registered the context itself, pooled or not, the scope keeps that registration and only points it at the emulator database; otherwise the scope registers the context.
- Any other `TestContainerFixtureWithConnectionString` returns a pass-through scope by default — consumers share the container's namespace; override `CreateScope` only when the service offers some other isolation unit (see below).
- Containers start **lazily** on first use: a filtered run only pays for the containers its factories actually consume, and concurrent factories share one startup task per container.
- A factory that should not consume every host container overrides `ShouldUseContainer` (e.g. a factory that swaps the broker for the in-memory test harness consumes only the database container).

The scope identifier defaults to the factory type name plus a random suffix (override `CreateScopeId()` to change it), so two classes using the same factory type still get distinct databases and virtual hosts.

To give your own container per-scope isolation, return a view from `CreateScope` that derives from `TestContainerWithConnectionStringScope<TContainer>` (or `TestContainerScope<TContainer>` for a container without a connection string). The base view forwards the host configuration and the connection string key to the shared container, so the view only describes its namespace:

```csharp
public sealed class SearchTestContainer : TestContainerFixtureWithConnectionString<SearchBuilder, SearchContainer>
{
    public override string ConnectionString => Container.GetConnectionString();
    public override string ConnectionStringKey => "search";

    // CreateIndexAsync and DeleteIndexAsync are your own methods that call the API of the search server.

    public override ITestContainer CreateScope(string scopeId) => new IndexScope(this, scopeId);

    private sealed class IndexScope(SearchTestContainer container, string index)
        : TestContainerWithConnectionStringScope<SearchTestContainer>(container, index)
    {
        private readonly string _index = index;

        // Point the scope's consumers at their own index.
        public override string ConnectionString => $"{Container.ConnectionString};DefaultIndex={_index}";

        protected override ValueTask CreateNamespaceAsync(string namespaceName) => Container.CreateIndexAsync(namespaceName);

        protected override ValueTask DeleteNamespaceAsync(string namespaceName) => Container.DeleteIndexAsync(namespaceName);
    }
}
```

The view creates the namespace when the factory starts and deletes it when the class finishes. Deleting is best-effort: a failure becomes a diagnostic message instead of a test failure, because the namespace goes away with the container anyway. The base view never resets the shared container; implement `IResettableResource` on the view when its namespace can be reset between tests. The token that `ResetAsync` gets is cancelled when the reset runs longer than 30 seconds. Implement `IStartupResource` on the view when the namespace needs setup through the application's services (for example creating a store through the registered `DbContext`): its `InitializeAsync` runs during host startup, after the database migrations and before the application's background services start. `CosmosTestContainerFixture` uses both interfaces.

A scope lives as long as its factory: one test class. All tests of the class — and the per-test hosts they build — share its database and virtual host. The database is reset after each test, but the queues are not purged, so a message that one test leaves in a queue is delivered during the next test of the class. Wait for the messages a test publishes before the test ends.

### Settings of the test host

The test host reads the same settings as the application on the PC of a developer, because it runs in the Development
environment. Control what it sees in `ConfigureCustomWebHost`:

```csharp
protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder
    .UseSetting("Carrier:SimulatorEnabled", "false")  // gives a setting a value
    .ClearSetting("KeyVault:Url")                     // makes a setting empty, so Program.cs adds no key vault
    .RemoveUserSecrets();                             // takes away the user secrets of the developer
```

- `ClearSetting(key)` sets the setting to an empty string. It wins over the appsettings files, the user secrets, the
  environment variables and the sources that `Program.cs` adds. The setting is empty and not missing, so test it with
  `string.IsNullOrEmpty`. The settings below the key keep their values.
- `RemoveUserSecrets()` makes a test that needs a user secret fail on the PC of the developer too, and not first in CI.
  A `secrets.json` file of the project itself stays.

`Program.cs` also reads settings before it calls `builder.Build()`. What it sees there depends on the method:

| Method | Before `builder.Build()` | After it |
|---|---|---|
| `ClearSetting` | Empty, when `Program.cs` gives its `args` to `WebApplication.CreateBuilder(args)` | Always empty |
| `RemoveUserSecrets` | The user secrets are still there | The user secrets are gone |

For a user secret that `Program.cs` reads before `builder.Build()`, add a `ClearSetting` or a `UseSetting` for that key.

> [!IMPORTANT]
> Give `args` to `WebApplication.CreateBuilder(args)`. The settings of a test reach `Program.cs` through them. Without
> them, the application does not get the Development environment or a value from `UseSetting`, and it gets the
> connection strings of the containers only when it calls `builder.Build()`. Code that reads a connection string before
> that moment then connects to another database than the test.

### Shared mocks

Register a mock on the factory when many tests of a class need it. The shared host then uses this one mock for the
whole class, so no test builds a host of its own:

```csharp
public sealed class AppWebFactory : BaseWebApplicationFactory<Program>
{
    public AppWebFactory(AppContainerHost containerHost) : base(containerHost)
    {
        // The setups given here are the start of every test. They are optional.
        AddSharedMock<IWeatherClient>(mock => mock
            .Setup(client => client.GetTemperatureAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20));
    }
}

public sealed class WeatherTests(AppWebFactory factory) : BaseIntegrationTestCase<Program>(factory), IClassFixture<AppWebFactory>
{
    [Fact]
    public async Task Warns_when_it_freezes()
    {
        SharedMock<IWeatherClient>()
            .Setup(client => client.GetTemperatureAsync("oslo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(-5);

        var warning = await Client.GetStringAsync("/warnings/oslo", CancellationToken);

        warning.ShouldBe("Frost");
        SharedMock<IWeatherClient>().Verify(client => client.GetTemperatureAsync("oslo", It.IsAny<CancellationToken>()), Times.Once);
    }
}
```

`SharedMock<T>()` and `GetMock<T>()` are different:

| | `SharedMock<T>()` | `GetMock<T>()` |
|---|---|---|
| Registered | One time, in the constructor of the factory | In the test |
| Host | The shared host of the class | A new host for this test, which costs time |
| Setup | At any time in the test | Register it before the first use of `Factory`, `Client` or `ScopedServices` |
| Use it when | Many tests need the mock | One test needs a mock and the other tests need the real service |

- The mock replaces every registration of the service, also one from `ConfigureCustomWebHost`. A registration with a key
  stays.
- A double that a test registers itself (`Use`, `GetMock`, `UseReal`) replaces the shared mock in the host of that test
  only. A per-test host with other doubles uses the same shared mock.
- After each test, the mock loses its setups and its recorded calls, and the default setups are applied again. This
  happens in the same pause as the reset of the database. A plain `BackgroundService` that calls the mock keeps running
  in that pause, unless the factory [pauses it too](#pausing-other-hosted-services).
- The recorded calls also hold what the application calls while a host starts or stops, and while its background services
  start again after a reset. The test that runs next sees these calls.
- A second `AddSharedMock` for the same service throws, and so does `SharedMock<T>()` for a service without a shared
  mock.

### Mocking outbound HTTP dependencies

For a service that calls an external API through an `HttpClient` from `IHttpClientFactory`, register an in-process HTTP mock on the factory. It replaces that client's primary message handler, so the real client code runs (URL building, serialization, the delegating-handler pipeline) and only the wire is faked. Both **typed** clients (`AddHttpClient<TClient, ...>()`, generic client types included) and **named** clients (`AddHttpClient("name")`) are supported; for typed clients the implementation type does not need to be accessible:

```csharp
public sealed class AppWebFactory : BaseWebApplicationFactory<Program>
{
    public AppWebFactory(AppContainerHost containerHost) : base(containerHost)
    {
        AddHttpMock<IWeatherClient>();   // typed:  AddHttpClient<IWeatherClient, WeatherClient>()
        AddHttpMock("inventory");        // named:  AddHttpClient("inventory")
    }
}
```

Retrieve the named mock the same way — `HttpMock("inventory")` (or `GetHttpMock("inventory")` on the factory) — and configure it exactly like the typed one.

Configure responses per test via `HttpMock<TClient>()` and inspect what was sent via `ReceivedRequests`:

```csharp
[Fact]
public async Task Uses_external_forecast()
{
    // Strongly-typed body, serialized to JSON, plus a response header:
    HttpMock<IWeatherClient>()
        .On(HttpMethod.Get, "/forecast/london")
        .RespondWith(HttpStatusCode.OK, new Forecast("London", 18))
        .WithHeader("X-Source", "mock");

    // Or replay a real response captured from the live endpoint and saved as a JSON document:
    HttpMock<IWeatherClient>()
        .On(HttpMethod.Get, "/forecast/paris")
        .RespondWithJson(HttpStatusCode.OK, await File.ReadAllTextAsync("captured/paris.json"));

    var result = await Client.GetAsync("/weather/london");

    HttpMock<IWeatherClient>().ReceivedRequests
        .ShouldContain(r => r.RequestUri!.AbsolutePath == "/forecast/london");
}
```

> [!IMPORTANT]
> When several rules match a request, the rule registered **first** wins. Moq and NSubstitute work the other way
> around: there the last setup wins. Register specific rules before general ones.

A request that no rule matches gets `501 Not Implemented`. The body names the method and the URI of the request.

`ReceivedRequests` keeps the method, the URI, the headers and the body of each request. Header names are
case-insensitive:

```csharp
var request = HttpMock<IWeatherClient>().ReceivedRequests.ShouldHaveSingleItem();
request.Headers["Authorization"].ShouldHaveSingleItem().ShouldBe("Bearer test-token");
```

Mock state is reset after each test, together with the database, so stubs and captured requests never leak between tests. The test case resets the mocks in its teardown, also when the test never used the host; a test does not call a reset itself.

### Keeping tables with fixed data

The reset between tests empties every table except the migrations history table. A table with fixed data that a migration
inserts, such as countries or roles, is then empty from the second test on. Override `TablesToKeep` on the database
fixture to keep such tables:

```csharp
using Respawn.Graph;

internal sealed class PostgresTestContainer
    : TestDatabaseContainerFixture<AppDbContext, PostgreSqlBuilder, PostgreSqlContainer>
{
    // Configure, DbAdapter, DbProviderFactory and ConnectionStringKey as above.

    protected override IReadOnlyCollection<Table> TablesToKeep => ["Countries", "Roles", new Table("billing", "Currencies")];
}
```

- **Names.** Write each name exactly as it is in the database. A name without a schema keeps the tables with that name in
  every schema; `new Table("billing", "Currencies")` keeps only the table of that schema. MySQL has no schemas inside a
  database, so the schema is ignored there.
- **Foreign key from a kept table to an emptied table.** This does not work, because the kept rows would be deleted too or
  would point to rows that are gone. The reset fails before it empties a table, and the message names both tables. Keep the
  other table too: when `Countries` has a foreign key to `Continents`, keep both.
- **Foreign key from an emptied table to a kept table.** This works: `Customers` is emptied, and `Countries` keeps its rows.
- **Rows that a test writes.** A kept table also keeps the rows that a test adds or changes, and its identity values do not
  start again. Keep only tables that the tests read.
- **Migrations history.** The reset always keeps the history table of the `DbContext` of the fixture, also when the
  application names it with `MigrationsHistoryTable("...")`. When another `DbContext` in the same database has a history
  table with a name of its own, add that table to `TablesToKeep`.
- **Other databases on the server.** An override cannot change this: the reset stays inside the database of the scope.

`CosmosTestContainerFixture` has no `TablesToKeep`. Its reset deletes the database and creates it again from the model, so
data that the model defines with `HasData` is there again after each reset.

#### A longer time for the reset

The reset of a database must finish within 30 seconds, or the test fails. Override `ResetTimeout` when a slow machine needs more:

```csharp
protected override TimeSpan? ResetTimeout => TimeSpan.FromMinutes(2);
```

The time covers the whole reset of the database and is also the command timeout of the statements that empty the tables.

### Resetting your own test doubles

A test double that keeps state in the test host's services — an in-memory email sender that records what it sent,
a stub store — is reset after each test when it implements `IResettableTestState` (from `Vulthil.Extensions.Testing`)
and is registered as one:

```csharp
public sealed class InMemoryEmailSender : IEmailSender, IResettableTestState
{
    private readonly ConcurrentQueue<Email> _sent = new();

    public IReadOnlyCollection<Email> Sent => _sent;

    public Task SendAsync(Email email, CancellationToken cancellationToken = default)
    {
        _sent.Enqueue(email);
        return Task.CompletedTask;
    }

    public ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        _sent.Clear();
        return ValueTask.CompletedTask;
    }
}

public sealed class AppWebFactory(AppContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
{
    protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
    {
        services.AddSingleton<InMemoryEmailSender>();
        services.AddSingleton<IEmailSender>(sp => sp.GetRequiredService<InMemoryEmailSender>());
        services.AddSingleton<IResettableTestState>(sp => sp.GetRequiredService<InMemoryEmailSender>());
    });
}
```

After each test, the test case resets every `IResettableTestState` of every live host of the class. The reset runs
in the same pause as the database reset and has a 30-second bound of its own; the token passed to `ResetAsync` is
cancelled when the bound runs out. The reset runs after each test, not before it: what the host records while it
starts, or while its background services restart after a reset, is visible to the test that runs next.

### Pausing other hosted services

The reset pauses only the hosted services that implement `IRestartableHostedService`. A plain `BackgroundService` — your
own or one of a library — keeps running while the reset empties the tables. When it uses the same tables at that
moment, the reset can fail with a deadlock, or the service writes rows that the next test finds. Give such a service to
`PauseDuringReset` in the constructor of the factory:

```csharp
public sealed class AppWebFactory : BaseWebApplicationFactory<Program>
{
    public AppWebFactory(AppContainerHost containerHost) : base(containerHost)
    {
        PauseDuringReset<InvoicePollingService>();

        // Varig keeps the types of its background services internal, so they are given by their assembly.
        PauseDuringReset(type => type.Assembly == typeof(VarigBuilder).Assembly);
    }
}
```

- The service then pauses wherever the restartable services pause: around each reset, and while a per-test host runs.
- After a pause, a **new instance** of the service starts, so state in its fields does not survive the reset. A
  registration that returns the same instance on every call, such as
  `AddHostedService(sp => sp.GetRequiredService<InvoicePollingService>())`, starts that instance again. The service must
  support a second start then.
- The predicate gets the implementation type of each hosted service. For a service that a factory delegate creates, that
  is the return type of the delegate.
- The host does not start when a call matches no hosted service, so a renamed or removed service does not turn the pause
  off unnoticed. It does not start either when a call matches an `IHostedLifecycleService`, which cannot be paused.
- When the `ExecuteAsync` of a paused `BackgroundService` throws while the service runs, the test host stops, as it does
  without the pause. `HostOptions.BackgroundServiceExceptionBehavior` applies.

For a service of your own that must also pause outside of tests, use
[`RestartableBackgroundService`](packages/vulthil-extensions-hosting.md) instead.

## Messaging Test Harness

`Vulthil.Messaging.TestHarness` provides an in-memory transport that runs your consumers with no broker and
captures every produced and consumed message for assertion. It is built entirely on the public
`Vulthil.Messaging.Transport` SDK, so it assembles the same execution plans — consumers, polymorphic dispatch,
per-consumer retry resolution — from your queue configuration that a real transport would. Dispatch is
synchronous — by the time a publish/send/request call returns, every consumer (and stub) it triggered has run,
so assertions need no polling. The exception is a message with a
[delivery time](#messages-with-a-delivery-time), which waits for the clock.

The harness routes messages as the broker does:

- A publish reaches every queue that has a matching subscription. As on RabbitMQ, a fanout or headers exchange ignores
  the [routing key](messaging.md#routing-keys), a direct exchange needs the same key, and a topic exchange compares the
  key with the pattern (`*` and `#`). Each queue gets its own copy and retries its consumers in rounds of its own.
- A message whose key matches no subscription reaches no queue. `Published<T>()` still captures it. The `Handle<T>` and
  `Respond` stubs run with any key, because the harness does not know the subscriptions of the service that they stand
  in for.
- `context.RoutingKey` is the key of the publish. For a send, it is the name of the queue.
- A send reaches only the queue that its address names: `queue:<name>`, or the path of an `amqp://`, `amqps://`, or
  `rabbitmq://` address. Queue names match case-sensitively.
- A send to a queue that the application does not configure runs none of its consumers, because on a broker that
  queue can belong to another service. `Sent<T>()` still captures the message, and the `Handle<T>` stubs still run.
- A send to a queue of the application that has no consumer for the message is
  [rejected by that queue](#messages-that-no-consumer-handles).
- A request is routed as a publish, so an `IConsumer<TRequest>` gets it too, and a request whose key matches no
  subscription gets no reply. A request consumer also runs for a message that is published or sent, but then nobody gets
  its reply.

Partition lanes are not simulated: dispatch is inline and ordered by call. The harness still calls the key selector of
`UsePartitioner`, because a queue rejects a message when the selector throws (see
[Messages that cannot be read](#messages-that-cannot-be-read)).

The harness runs each delivery through the core `DeliveryDispatcher`, the same delivery rules the RabbitMQ transport
and any custom transport use (see [Writing a Custom Transport](messaging.md#writing-a-custom-transport)):

- Consumers of one message retry in rounds: each round re-runs only the consumers that failed, so a consumer that
  completed never runs twice. Retries run back-to-back, without the configured delays. As on the broker, a retry reads
  the message again, so a consumer does not see what it changed in the message before. Only an
  [in-memory policy](messaging.md#retries) and a partitioned queue retry with the same object.
- Every attempt gets its own DI scope.
- A one-way consumer that has failed for good publishes a `Fault<T>`, while the publish call itself completes
  normally. The fault is observable via `Published<Fault<TMessage>>()` and runs any `Handle<Fault<TMessage>>`
  stub, but, as on the broker, it never reaches a registered `IConsumer<Fault<TMessage>>`. A stub that throws does not
  change the delivery (see [Stubs that throw](#stubs-that-throw)).
- When the queue has a dead-letter queue (`UseDeadLetterQueue()`), the harness keeps the message that failed for good.
  The application's `IDeadLetterReplayer` then delivers it to that queue again, by the same rules as on the broker:
  every consumer of the queue runs, and a message that fails again is kept again. The consumers have run when the
  replay call completes. A shared dead-letter queue is not simulated: the harness keeps the messages for each queue.
- When the caller's cancellation token ends a delivery, a publish or send throws `OperationCanceledException` and
  a request returns a `Messaging.Request.Cancelled` failure. A consumer's own `OperationCanceledException` is an
  ordinary failure and is retried. A stub's own is thrown after the delivery, as any other exception of a stub.

### Composing a harness (unit/component tests)

Call `UseTestHarness()` in place of a broker transport, then resolve `ITestHarness` alongside the usual
`IPublisher`/`ISendEndpoint`/`IRequester`:

```csharp
var builder = Host.CreateApplicationBuilder();
builder.AddMessaging(messaging =>
{
    messaging.ConfigureQueue("orders", q => q.AddConsumer<OrderCreatedConsumer>());
    messaging.UseTestHarness();
});
using var host = builder.Build();
using var scope = host.Services.CreateScope();

var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
var harness = host.Services.GetRequiredService<ITestHarness>();

await publisher.PublishAsync(new OrderCreatedEvent(orderId));

harness.Published<OrderCreatedEvent>().ShouldHaveSingleItem().Message.OrderId.ShouldBe(orderId);
harness.Consumed<OrderCreatedEvent>().ShouldHaveSingleItem();
```

`ITestHarness` exposes `Published<T>()`, `Sent<T>()`, `Consumed<T>()`, and `Requested<T>()` (each returns the
matching `CapturedMessage<T>` items — `.Message` is the payload, `.Envelope` the wire metadata), plus `Clear()`.

A send does not write its address into the envelope, so a `Sent<T>()` item carries it as `.DestinationAddress`. A
test can check where a message was sent, also when the address names a queue of another service:

```csharp
var sendEndpoints = scope.ServiceProvider.GetRequiredService<ISendEndpointProvider>();
var endpoint = await sendEndpoints.GetSendEndpointAsync(new Uri("queue:billing-commands"));
await endpoint.SendAsync(new ChargeOrderCommand(orderId));

harness.Sent<ChargeOrderCommand>().ShouldHaveSingleItem().DestinationAddress.ShouldBe(new Uri("queue:billing-commands"));
```

### Messages with a delivery time

A message with a [delivery time](messaging.md#delayed-messages) is captured at once, with the time as `.DeliveryTime`.
Its consumers and stubs run when the registered `TimeProvider` reaches the time. Register a fake clock, such as
`FakeTimeProvider` from `Microsoft.Extensions.TimeProvider.Testing`, to move the time in the test:

```csharp
var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
builder.Services.AddSingleton<TimeProvider>(clock);
// ...compose the harness and build the host as above, then:

await publisher.PublishAsync(new PaymentReminder(orderId), context =>
{
    context.SetDeliveryTime(clock.GetUtcNow().AddHours(24));
    return ValueTask.CompletedTask;
});
harness.Consumed<PaymentReminder>().ShouldBeEmpty();

clock.Advance(TimeSpan.FromHours(24));
await harness.WaitForDueMessagesAsync();
harness.Consumed<PaymentReminder>().ShouldHaveSingleItem();
```

- `WaitForDueMessagesAsync()` waits until every message that is due has run its consumers and stubs. Call it after the
  test moves the clock and before the assertions. The publish of such a message is complete long before its delivery, so
  this call also throws the exception of a `Handle<T>` stub.
- One move of the clock delivers the messages one at a time, in the order of their delivery times. All of their
  consumers see the time that the clock moved to. Move the clock in steps when a consumer reads it.
- While the host is stopped or paused, the messages wait. The ones that are due are delivered when it starts again.
- The reset after each test drops the messages that still wait. `Clear()` keeps them.
- The harness holds the message for every queue. It does not check that the queue is a quorum queue or that the broker
  is new enough.

### Resetting between tests

`ITestHarness` is registered as a singleton, so one host keeps one harness for every test it serves. The harness is
also registered as an `IResettableTestState`, so `BaseIntegrationTestCase` resets it after each test: it clears the
captured and the dead-lettered messages, removes the `Handle`/`Respond` stubs, and drops the messages that wait for
their delivery time (see
[Resetting your own test doubles](#resetting-your-own-test-doubles)). A test needs no setup code for this.

The reset runs after each test, so messages that the host publishes while it starts are visible to the first test
that uses the host. To ignore them, assert on the ids the test used, or call `Clear()` in the test body after the
test registers its doubles. Do not call it from `InitializeAsyncCore()`: resolving the harness there builds the host before
the test can register its doubles.

`Clear()` empties only the captured messages and keeps the stubs and the dead-lettered messages, for a test that
asserts in phases. A host that you
build yourself and keep across tests is not reset for you; reset it from your per-test teardown:

```csharp
foreach (var testState in host.Services.GetServices<IResettableTestState>())
{
    await testState.ResetAsync(cancellationToken);
}
```

A harness resolved from a fresh host per test (a new `Host.CreateApplicationBuilder().Build()` in the constructor,
disposed in teardown, as in the snippet above) needs no reset, since each test gets its own instance.

### Mocking responses

A test can stand in for an external service. `Respond<TRequest, TResponse>` answers a request (taking precedence
over a real request consumer), and `Handle<TMessage>` reacts to a published or sent message — useful to fake a
downstream service that publishes a follow-up:

```csharp
harness.Respond<GetWeatherRequest, WeatherForecast>(ctx => new WeatherForecast(ctx.Message.City, 20));
harness.Handle<OrderShippedEvent>(ctx => { observed.Add(ctx.Message.OrderId); return Task.CompletedTask; });

var result = await requester.RequestAsync<GetWeatherRequest, WeatherForecast>(new GetWeatherRequest("Oslo"));
result.Value.TemperatureC.ShouldBe(20);
```

A request with neither a responder nor a registered request consumer **times out** with a
`Messaging.Request.Timeout` failure — just as it would against a real broker, where no consumer means no reply;
a request consumer that throws surfaces as a `Messaging.Request.Failure`.

### Stubs that throw

A `Handle<T>` stub can contain an assertion. When the stub throws, the harness first completes the delivery: every queue
gets the message, every consumer and every other stub runs, every fault is captured, and a message that failed for good
is kept for a replay. Only then does the call throw the exception:

- The publish, send, request, or replay call of the test throws it. For a message with a delivery time,
  `WaitForDueMessagesAsync()` throws it.
- A consumer or another stub that publishes the message does not get the exception, because on a broker it cannot see
  what another service does. Its call completes, so the stub causes no retry, fault, or dead letter. The outermost call,
  which the test made, throws the exception, also when consumers publish to other consumers.
- A request throws it when the request consumer or the `Respond` stub published the message. The reply is then complete,
  but the test gets the exception and not the result.
- A single exception is thrown itself. Several come in one `AggregateException`, in the order in which the stubs threw
  them.
- A replay delivers all of its messages before it throws, so only a message that failed again is left for the next one.
- When the caller's cancellation token ends the delivery, the call throws `OperationCanceledException`. What the stubs
  threw before that is its `InnerException`.

```csharp
harness.Handle<Fault<OrderCreatedEvent>>(context =>
{
    context.Message.ExceptionMessage.ShouldBe("Out of stock");
    return Task.CompletedTask;
});

// Throws the exception of the assertion when the fault has another message.
await publisher.PublishAsync(new OrderCreatedEvent(orderId));
```

A stub that throws does not make the publish of a consumer fail. To test a consumer whose publish fails, let a
[publish filter](messaging.md#publish-filters) throw for the message.

Code that publishes with no delivery around it, such as an endpoint or the outbox relay, gets the exception itself. The
relay logs it and publishes the message again until the message is dead-lettered, so the test does not get the exception.
The same is true for a publish that a consumer starts but does not wait for, when it ends after the call of the test. In
such a test, collect the messages in the stub and assert on them in the test body.

### Messages that no consumer handles

A message can be sent to a queue of the application that has no consumer for its type. The harness does then what
[the broker does](messaging.md#poison-deliveries):

- The send completes, because a sender never sees this. No consumer runs, and no retry and no `Fault<T>` comes.
- The harness logs a warning with the queue and the message type. It has the event id of the RabbitMQ transport, 1101.
- The message is kept for a replay when the queue has a dead-letter queue. A replay keeps it again while there is still
  no consumer for it.

A `Handle<T>` stub for the message still runs, but the message is kept all the same: the stub stands in for another
service, and that service cannot empty a queue of this application.

### Messages that cannot be read

The harness writes each message as JSON and reads it again for each queue, as a broker transport does. Some messages
cannot be read: a member has an interface type, a required member is missing, or a constructor rejects the values. The queue then
rejects the message, as [on the broker](messaging.md#poison-deliveries): none of its consumers runs, no retry and no
`Fault<T>` comes, and the message is kept for a replay when the queue has a dead-letter queue. The other queues and the
stubs still get the message.

On a broker, the log and the dead-letter queue show such a message. In a test, the call of the test throws the
exception, by the same rules as for [a stub that throws](#stubs-that-throw). A consumer that publishes the message
finishes, and the outermost call throws.

The same is true when a delivery fails outside of the consumers: when the key selector of `UsePartitioner` throws, or when
a scoped service throws while the scope of the consumer ends.

Nobody answers a request that cannot be read, so a consumer that makes one gets a `Messaging.Request.Timeout` failure.
The outermost call throws the exception. When the test itself makes the request, the request call throws it.

### What the harness does not simulate

- **A fault address that names a queue of the application** (`SetFaultAddress`): the harness only captures the fault.
  RabbitMQ sends it to that queue, which has no consumer for it and dead-letters it.
- **A reply address** (`SetResponseAddress`): the harness gives the reply to the requester, and drops the reply to a send.
  RabbitMQ sends the reply to that address, so the requester gets a timeout.
- **The timeout of a request**: the harness waits until the request consumer is done. On RabbitMQ, a slow consumer gives a
  `Messaging.Request.Timeout` failure.
- **A consumer on a dead-letter queue**: the harness only keeps the message for a replay. On RabbitMQ, that consumer gets
  the message.
- **The fault type of a consumer of an interface or a base type**: for an `IConsumer<IOrderEvent>`, the harness captures a
  `Fault<IOrderEvent>`. On RabbitMQ, the fault has the type of the message, such as `OrderCreated`.
- **A `Respond` stub for a message that is published or sent**: the stub answers only requests. The message runs the real
  request consumer, as on RabbitMQ.

### Swapping the transport in integration tests

To exercise the production composition root without a broker, call `ReplaceTransportWithTestHarness()` from the
test host's service hook (for example a `WebApplicationFactory`). It swaps the registered transport for the
harness and leaves the rest of the application untouched — production code is not modified for tests:

```csharp
public sealed class AppWebFactory(AppContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
{
    protected override void ConfigureCustomWebHost(IWebHostBuilder builder)
        => builder.ConfigureServices(services => services.ReplaceTransportWithTestHarness());
}
```

The orphaned broker registrations remain but are never resolved, so no connection is attempted. Disable the
broker's own health check via configuration (for example `Aspire:RabbitMQ:Client:DisableHealthChecks`) if a
readiness probe would otherwise wait on it.

See [Messaging](messaging.md) for more on the messaging architecture.
