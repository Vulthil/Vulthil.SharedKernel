using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Infrastructure;
using Vulthil.SharedKernel.Infrastructure.MySql;
using Vulthil.SharedKernel.Infrastructure.Npgsql;
using Vulthil.SharedKernel.Infrastructure.SqlServer;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// Boots a minimal generic host through the real provider registration path (<c>AddDbContext</c> + provider
/// <c>Use*</c> + <c>EnableOutboxProcessing</c>) against a per-class database on a shared container. The host is
/// built but never started, so no background service runs: tests drive the outbox store directly for deterministic
/// relay batches.
/// </summary>
/// <typeparam name="TDbContext">The provider-mapped context under test.</typeparam>
public abstract class ProviderOutboxHostFixture<TDbContext>(IntegrationTestContainerHost containerHost) : IAsyncLifetime
    where TDbContext : DbContext, ISaveOutboxMessages
{
    private ITestContainer? _databaseScope;
    private IHost? _host;

    public IServiceProvider Services => _host?.Services
        ?? throw new InvalidOperationException("The fixture has not been initialized.");

    /// <summary>
    /// Gets the signal the host's outbox wiring wakes the relay through, counting the wake-ups instead.
    /// </summary>
    public CountingOutboxSignal Signal { get; } = new();

    protected abstract ITestContainer SelectContainer(IntegrationTestContainerHost host);

    protected abstract void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey);

    public async ValueTask InitializeAsync()
    {
        var container = SelectContainer(containerHost);
        await containerHost.EnsureStartedAsync(container);

        _databaseScope = ((ITestContainerScopeProvider)container).CreateScope(CreateScopeId());
        await _databaseScope.InitializeAsync();
        var connectionSource = (ITestContainerWithConnectionString)_databaseScope;

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{connectionSource.ConnectionStringKey}"] = connectionSource.ConnectionString;

        // The outbox engine registers its signal with TryAdd, so registering this one first makes the real wiring
        // wake the counting signal.
        builder.Services.AddSingleton<IOutboxSignal>(Signal);
        RegisterDatabase(builder, connectionSource.ConnectionStringKey);

        _host = builder.Build();
        await _host.Services.EnsureCreatedAsync<TDbContext>();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _host?.Dispose();
        await (_databaseScope?.DisposeAsync() ?? ValueTask.CompletedTask);
    }

    /// <summary>
    /// Deletes every outbox row (and any provider-specific probe state) and clears the counted relay wake-ups, so the
    /// next test starts from a clean slate.
    /// </summary>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    public async Task ResetOutboxStateAsync(CancellationToken cancellationToken)
    {
        await using var scope = Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TDbContext>();
        await context.OutboxMessages.ExecuteDeleteAsync(cancellationToken);
        await ResetAdditionalStateAsync(context, cancellationToken);
        Signal.Reset();
    }

    protected virtual Task ResetAdditionalStateAsync(TDbContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    private string CreateScopeId()
    {
        var name = new string([.. GetType().Name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);
        if (name.Length > 24)
        {
            name = name[..24];
        }

        return $"{name}_{Guid.NewGuid().ToString("N")[..8]}";
    }
}

/// <summary>
/// Host fixture for the MySQL outbox tests: registers <see cref="MySqlOutboxDbContext"/> through <c>UseMySql</c>, with
/// both of its options delegates.
/// </summary>
public sealed class MySqlOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<MySqlOutboxDbContext>(containerHost)
{
    /// <summary>
    /// Gets the command timeout, in seconds, that the fixture sets through the MySQL options delegate of <c>UseMySql</c>.
    /// </summary>
    public const int CommandTimeoutSeconds = 45;

    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<MySqlTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<MySqlOutboxDbContext>(database => database
            .UseMySql(
                connectionStringKey,
                configureMySql: mySql => mySql.CommandTimeout(CommandTimeoutSeconds),
                configureDbContextOptions: options => options.AddInterceptors(new MarkerCommandInterceptor()))
            .EnableOutboxProcessing());

    /// <summary>
    /// An interceptor that changes nothing; the fixture adds it through the <c>DbContextOptionsBuilder</c> delegate of
    /// <c>UseMySql</c>, so a test can find it in the context options.
    /// </summary>
    public sealed class MarkerCommandInterceptor : DbCommandInterceptor;

    protected override Task ResetAdditionalStateAsync(MySqlOutboxDbContext context, CancellationToken cancellationToken) =>
        context.Probes.ExecuteDeleteAsync(cancellationToken);
}

/// <summary>
/// Host fixture for the renamed-model MySQL relay test: registers <see cref="RenamedMySqlOutboxDbContext"/>.
/// </summary>
public sealed class RenamedMySqlOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<RenamedMySqlOutboxDbContext>(containerHost)
{
    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<MySqlTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<RenamedMySqlOutboxDbContext>(database => database
            .UseMySql(connectionStringKey)
            .EnableOutboxProcessing());
}

/// <summary>
/// Host fixture for the relational outbox store tests on the reference dialect: registers
/// <see cref="NpgsqlOutboxDbContext"/> through <c>UseNpgsql</c>.
/// </summary>
public sealed class NpgsqlOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<NpgsqlOutboxDbContext>(containerHost)
{
    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<PostgreSqlTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<NpgsqlOutboxDbContext>(database => database
            .UseNpgsql(connectionStringKey)
            .EnableOutboxProcessing());

    protected override Task ResetAdditionalStateAsync(NpgsqlOutboxDbContext context, CancellationToken cancellationToken) =>
        context.Probes.ExecuteDeleteAsync(cancellationToken);
}

/// <summary>
/// Host fixture for the renamed-model PostgreSQL relay test: registers <see cref="RenamedNpgsqlOutboxDbContext"/>.
/// </summary>
public sealed class RenamedNpgsqlOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<RenamedNpgsqlOutboxDbContext>(containerHost)
{
    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<PostgreSqlTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<RenamedNpgsqlOutboxDbContext>(database => database
            .UseNpgsql(connectionStringKey)
            .EnableOutboxProcessing());
}

/// <summary>
/// Host fixture for the SQL Server outbox tests: registers <see cref="SqlServerOutboxDbContext"/> through
/// <c>UseSqlServer</c>, with both of its options delegates.
/// </summary>
public sealed class SqlServerOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<SqlServerOutboxDbContext>(containerHost)
{
    /// <summary>
    /// Gets the command timeout, in seconds, that the fixture sets through the settings delegate of <c>UseSqlServer</c>.
    /// </summary>
    public const int CommandTimeoutSeconds = 45;

    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<SqlServerTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<SqlServerOutboxDbContext>(database => database
            .UseSqlServer(
                connectionStringKey,
                configureSettings: settings => settings.CommandTimeout = CommandTimeoutSeconds,
                configureDbContextOptions: options => options.AddInterceptors(new MarkerCommandInterceptor()))
            .EnableOutboxProcessing());

    /// <summary>
    /// An interceptor that changes nothing; the fixture adds it through the <c>DbContextOptionsBuilder</c> delegate of
    /// <c>UseSqlServer</c>, so a test can find it in the context options.
    /// </summary>
    public sealed class MarkerCommandInterceptor : DbCommandInterceptor;

    protected override Task ResetAdditionalStateAsync(SqlServerOutboxDbContext context, CancellationToken cancellationToken) =>
        context.Probes.ExecuteDeleteAsync(cancellationToken);
}

/// <summary>
/// Host fixture for the renamed-model SQL Server relay test: registers <see cref="RenamedSqlServerOutboxDbContext"/>.
/// </summary>
public sealed class RenamedSqlServerOutboxHostFixture(IntegrationTestContainerHost containerHost) : ProviderOutboxHostFixture<RenamedSqlServerOutboxDbContext>(containerHost)
{
    protected override ITestContainer SelectContainer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<SqlServerTestContainer>().Single();

    protected override void RegisterDatabase(IHostApplicationBuilder builder, string connectionStringKey) =>
        builder.AddDbContext<RenamedSqlServerOutboxDbContext>(database => database
            .UseSqlServer(connectionStringKey)
            .EnableOutboxProcessing());
}
