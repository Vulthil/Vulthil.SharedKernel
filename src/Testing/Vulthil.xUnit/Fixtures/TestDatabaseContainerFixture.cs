using System.Data.Common;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Respawn;
using Respawn.Graph;
using Testcontainers.Xunit;
using Xunit.Sdk;

namespace Vulthil.xUnit.Fixtures;

/// <summary>
/// Fixture that wraps a database container, applies EF Core migrations, and supports Respawn-based data resets between
/// tests. When owned by a <see cref="ContainerHost"/>, <see cref="CreateScope"/> gives every consuming factory its own
/// uniquely named database on the shared server, so parallel test classes never see each other's data.
/// </summary>
public abstract class TestDatabaseContainerFixture<TDbContext, TBuilderEntity, TContainerEntity>
    : DbContainerFixture<TBuilderEntity, TContainerEntity>, ITestContainerWithConnectionString, ITestContainerScopeProvider
    where TDbContext : DbContext
    where TBuilderEntity : IContainerBuilder<TBuilderEntity, TContainerEntity, IContainerConfiguration>, new()
    where TContainerEntity : IContainer, IDatabaseContainer
{
    /// <summary>
    /// Initializes the fixture. Container logs go to <paramref name="messageSink"/> when one is given, otherwise to
    /// the current test context's diagnostic messages, so nothing has to be injected.
    /// </summary>
    /// <param name="messageSink">
    /// The xUnit diagnostic message sink for container logs, or <see langword="null"/> to use the current test
    /// context's diagnostic messages.
    /// </param>
    protected TestDatabaseContainerFixture(IMessageSink? messageSink = null)
        : base(messageSink ?? TestContextMessageSink.Instance)
    {
    }

    /// <summary>
    /// Gets the Respawn database adapter matching the container's database engine.
    /// </summary>
    protected abstract IDbAdapter DbAdapter { get; }
    /// <summary>
    /// Gets the configuration key name where the connection string should be injected.
    /// </summary>
    public abstract string ConnectionStringKey { get; }

    /// <summary>
    /// Gets the tables that the reset between tests does not empty, for example tables with fixed data that a migration
    /// inserts. The default is none: the reset then empties every table except the migrations history table.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reset always keeps the migrations history table of <typeparamref name="TDbContext"/>, also when the
    /// application gives it another name, so an override does not have to add it. Add the history table of another context
    /// in the same database when it does not have the default name.
    /// </para>
    /// <para>
    /// Write each name exactly as it is in the database. A name without a schema keeps the tables with that name in every
    /// schema; use <see cref="Table(string, string)"/> to keep the table of one schema. MySQL has no schemas inside a
    /// database, so the schema is ignored there.
    /// </para>
    /// <para>
    /// A table that is kept cannot have a foreign key to a table that is emptied, because its rows would be deleted too or
    /// would point to rows that are gone. The reset then fails, empties nothing, and names both tables; keep the other
    /// table too. The opposite direction works: a table that is emptied can have a foreign key to a table that is kept.
    /// </para>
    /// <para>
    /// The tables keep the rows that the tests write to them, and their identity values do not start again.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// protected override IReadOnlyCollection&lt;Table&gt; TablesToKeep => ["Countries", new Table("lookup", "Currencies")];
    /// </code>
    /// </example>
    protected virtual IReadOnlyCollection<Table> TablesToKeep => [];

    /// <summary>
    /// Gets how long one reset between tests can take, or <see langword="null"/>, the default, for the 30 seconds that
    /// every reset step gets. The time covers the whole reset of a scope and is also the command timeout of the
    /// statements that empty the tables. Set a longer time when a slow machine needs it, at most one day.
    /// </summary>
    protected virtual TimeSpan? ResetTimeout => null;

    /// <inheritdoc />
    public virtual void ConfigureWebHost(IWebHostBuilder builder)
    {
    }

    /// <inheritdoc />
    /// <remarks>
    /// The base implementation decorates the application's <see cref="DbContextOptions{TContext}"/> registration to
    /// ignore <see cref="CoreEventId.ManyServiceProvidersCreatedWarning"/>. With shared containers every test class
    /// fixture (and every per-test <c>WithWebHostBuilder</c> clone) builds its own host, and therefore its own EF Core
    /// internal service provider, so large suites trip that warning even though each host is correct. Overrides should
    /// call <see langword="base"/> to preserve this behavior.
    /// </remarks>
    public virtual void ConfigureServices(IServiceCollection services) => IgnoreManyServiceProvidersWarning(services);

    private static void IgnoreManyServiceProvidersWarning(IServiceCollection services)
    {
        var optionsDescriptor = services.LastOrDefault(service => service.ServiceType == typeof(DbContextOptions<TDbContext>));
        if (optionsDescriptor?.ImplementationFactory is not { } originalFactory)
        {
            return;
        }

        services.Remove(optionsDescriptor);
        services.Add(new ServiceDescriptor(
            optionsDescriptor.ServiceType,
            serviceProvider => new DbContextOptionsBuilder<TDbContext>((DbContextOptions<TDbContext>)originalFactory(serviceProvider))
                .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options,
            optionsDescriptor.Lifetime));
    }

    /// <summary>
    /// Creates a scope view backed by its own database on this server, named after <paramref name="scopeId"/>. The
    /// view creates the database when it initializes, applies migrations through
    /// <see cref="ITestDatabaseContainer.MigrateDatabaseAsync"/>, resets it with Respawn between tests, and drops it
    /// (best-effort) when disposed. The server container itself keeps running for other scopes.
    /// </summary>
    /// <param name="scopeId">A short, unique, lowercase identifier for the scope; sanitized into a database name.</param>
    /// <returns>The scoped container view.</returns>
    /// <exception cref="InvalidOperationException">
    /// <see cref="ResetTimeout"/> is not longer than zero, or is longer than one day.
    /// </exception>
    public virtual ITestContainer CreateScope(string scopeId)
    {
        ThrowOnUnusableResetTimeout();

        var databaseName = SanitizeDatabaseName(scopeId);
        return new DatabaseScope(this, BuildScopedConnectionString(databaseName), databaseName);
    }

    /// <summary>
    /// Builds a connection string pointing at <paramref name="databaseName"/> on this server by rewriting the
    /// container's default connection string. Override when the provider does not use the <c>Database</c> keyword.
    /// </summary>
    /// <param name="databaseName">The database the returned connection string should target.</param>
    /// <returns>The scoped connection string.</returns>
    protected virtual string BuildScopedConnectionString(string databaseName)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseName);

        var connectionStringBuilder = DbProviderFactory.CreateConnectionStringBuilder()
            ?? throw new InvalidOperationException(
                $"'{DbProviderFactory.GetType().Name}' does not supply a DbConnectionStringBuilder; override {nameof(BuildScopedConnectionString)}.");
        connectionStringBuilder.ConnectionString = ConnectionString;
        connectionStringBuilder["Database"] = databaseName;
        return connectionStringBuilder.ConnectionString;
    }

    /// <summary>
    /// Creates the database <paramref name="databaseName"/> on the server, using a connection to the container's
    /// default database. Override for engines that need non-standard DDL.
    /// </summary>
    /// <param name="databaseName">The name of the database to create.</param>
    /// <returns>A task representing the asynchronous work.</returns>
    protected virtual Task CreateDatabaseAsync(string databaseName) =>
        ExecuteServerCommandAsync($"CREATE DATABASE {SanitizeDatabaseName(databaseName)}");

    /// <summary>
    /// Drops the database <paramref name="databaseName"/> on the server. Invoked best-effort when a scope is
    /// disposed; any failure is reported as a diagnostic message rather than a test failure, because the server
    /// container is torn down with the host anyway. The default issues engine-appropriate DDL based on
    /// <see cref="DbAdapter"/> — PostgreSQL terminates lingering (pooled) sessions with <c>WITH (FORCE)</c>, SQL Server
    /// switches the database to single-user first — so consumers normally never override this.
    /// </summary>
    /// <param name="databaseName">The name of the database to drop.</param>
    /// <returns>A task representing the asynchronous work.</returns>
    protected virtual Task DropDatabaseAsync(string databaseName)
    {
        var name = SanitizeDatabaseName(databaseName);

        var commandText = DbAdapter switch
        {
            var adapter when ReferenceEquals(adapter, Respawn.DbAdapter.Postgres) =>
                $"DROP DATABASE IF EXISTS {name} WITH (FORCE)",
            var adapter when ReferenceEquals(adapter, Respawn.DbAdapter.SqlServer) =>
                $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {name}; END",
            _ => $"DROP DATABASE IF EXISTS {name}",
        };

        return ExecuteServerCommandAsync(commandText);
    }

    /// <summary>
    /// Executes a single DDL command against the container's default database.
    /// </summary>
    /// <param name="commandText">The command text to execute.</param>
    /// <returns>A task representing the asynchronous work.</returns>
    protected async Task ExecuteServerCommandAsync(string commandText)
    {
        ArgumentException.ThrowIfNullOrEmpty(commandText);

        var connection = await OpenConnectionAsync().ConfigureAwait(false);
        await using var connectionDisposer = connection.ConfigureAwait(false);

        var command = connection.CreateCommand();
        await using var commandDisposer = command.ConfigureAwait(false);
#pragma warning disable CA2100 // DDL against the test container; identifiers are sanitized and cannot be parameterized.
        command.CommandText = commandText;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Normalizes <paramref name="scopeId"/> into an identifier that is safe to use unquoted as a database name on
    /// any supported engine: lowercase ASCII letters, digits and underscores, starting with a letter, at most 63
    /// characters.
    /// </summary>
    /// <param name="scopeId">The scope identifier to normalize.</param>
    /// <returns>The sanitized database name.</returns>
    protected static string SanitizeDatabaseName(string scopeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(scopeId);

        var sanitized = new string([.. scopeId.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_')]);
        if (!char.IsAsciiLetter(sanitized[0]))
        {
            sanitized = $"db_{sanitized}";
        }

        return sanitized.Length <= 63 ? sanitized : sanitized[..63];
    }

    private void ThrowOnUnusableResetTimeout()
    {
        // The reset starts a timer with this time while the hosted services are stopped. A time that no timer takes would
        // throw there, and the services would never start again.
        if (ResetTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1)))
        {
            throw new InvalidOperationException(
                $"The {nameof(ResetTimeout)} of '{GetType().Name}' is {timeout}. It must be longer than zero and at most one day.");
        }
    }

    private sealed class DatabaseScope(
        TestDatabaseContainerFixture<TDbContext, TBuilderEntity, TContainerEntity> fixture,
        string connectionString,
        string databaseName)
        : TestContainerWithConnectionStringScope<TestDatabaseContainerFixture<TDbContext, TBuilderEntity, TContainerEntity>>(fixture, databaseName),
            ITestDatabaseContainer, IHasResetTimeout
    {
        private const int MaxMigrationAttempts = 10;
        private const int MigrationRetryDelayMilliseconds = 250;

        private readonly string _databaseName = databaseName;
        private Table _migrationsHistoryTable = HistoryRepository.DefaultTableName;
        private Respawner? _respawner;
        private bool _hasBeenMigrated;

        public override string ConnectionString => connectionString;

        public TimeSpan? ResetTimeout => Container.ResetTimeout;

        public async ValueTask MigrateDatabaseAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            if (_hasBeenMigrated)
            {
                return;
            }

            var dbContext = serviceProvider.GetRequiredService<TDbContext>();
            _migrationsHistoryTable = MigrationsHistoryTableOf(dbContext);

            for (var attempt = 1; attempt <= MaxMigrationAttempts; attempt++)
            {
                if (!(await dbContext.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
                {
                    _hasBeenMigrated = true;
                    return;
                }

                try
                {
                    await dbContext.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                    _hasBeenMigrated = true;
                    return;
                }
                catch when (attempt < MaxMigrationAttempts && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(MigrationRetryDelayMilliseconds, cancellationToken).ConfigureAwait(false);
                }
            }

            throw new InvalidOperationException(
                $"Pending migrations for '{typeof(TDbContext).Name}' did not complete after {MaxMigrationAttempts} attempts.");
        }

        public async ValueTask ResetAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            if (!_hasBeenMigrated)
            {
                return;
            }

            var respawner = await GetOrCreateRespawnerAsync(cancellationToken).ConfigureAwait(false);

            var connection = await OpenScopedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var _ = connection.ConfigureAwait(false);
            await respawner.ResetAsync(connection).ConfigureAwait(false);
        }

        protected override ValueTask CreateNamespaceAsync(string namespaceName) => new(Container.CreateDatabaseAsync(namespaceName));

        protected override ValueTask DeleteNamespaceAsync(string namespaceName) => new(Container.DropDatabaseAsync(namespaceName));

        private async ValueTask<Respawner> GetOrCreateRespawnerAsync(CancellationToken cancellationToken)
        {
            if (_respawner is not null)
            {
                return _respawner;
            }

            var connection = await OpenScopedConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var _ = connection.ConfigureAwait(false);
            var options = CreateRespawnerOptions();
            if (Container.TablesToKeep.Count > 0)
            {
                await KeptTableForeignKeys.ThrowOnForeignKeyToResetTableAsync(connection, options, cancellationToken).ConfigureAwait(false);
            }

            _respawner = await Respawner.CreateAsync(connection, options).ConfigureAwait(false);
            return _respawner;
        }

        private static Table MigrationsHistoryTableOf(TDbContext dbContext)
        {
            var options = RelationalOptionsExtension.Extract(dbContext.GetService<IDbContextOptions>());
            return new Table(options.MigrationsHistoryTableSchema, options.MigrationsHistoryTableName ?? HistoryRepository.DefaultTableName);
        }

        private RespawnerOptions CreateRespawnerOptions()
        {
            var isMySql = ReferenceEquals(Container.DbAdapter, Respawn.DbAdapter.MySql);
            // Another context in the same database can use the default name while this one has a name of its own.
            Table[] keptTables = [HistoryRepository.DefaultTableName, _migrationsHistoryTable, .. Container.TablesToKeep];

            return new RespawnerOptions
            {
                DbAdapter = Container.DbAdapter,
                WithReseed = true,
                // For a table with a schema, Respawn joins the schema and the name with '+', and MySQL then compares
                // numbers instead of names, so with one such table Respawn finds no table to empty.
                TablesToIgnore = [.. isMySql ? keptTables.Select(table => new Table(table.Name)) : keptTables],
                // A MySQL database is a schema, and the information schema lists the tables of every database on the
                // server. Without this the reset of one scope would also empty, and lock, the databases of the other
                // scopes on the shared server.
                SchemasToInclude = isMySql ? [_databaseName] : [],
                CommandTimeout = Container.ResetTimeout is { } timeout ? (int)Math.Ceiling(timeout.TotalSeconds) : null,
            };
        }

        private async Task<DbConnection> OpenScopedConnectionAsync(CancellationToken cancellationToken)
        {
            var connection = Container.DbProviderFactory.CreateConnection()
                ?? throw new InvalidOperationException(
                    $"'{Container.DbProviderFactory.GetType().Name}' does not supply a DbConnection.");

            try
            {
                connection.ConnectionString = connectionString;
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
