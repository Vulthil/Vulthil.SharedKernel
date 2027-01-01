using System.Data.Common;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Respawn;
using Respawn.Graph;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit;
using Vulthil.xUnit.Fixtures;
using Country = Vulthil.IntegrationTests.Fixtures.ResetProbeDbContext.Country;
using Customer = Vulthil.IntegrationTests.Fixtures.ResetProbeDbContext.Customer;

namespace Vulthil.IntegrationTests;

/// <summary>
/// What the reset between tests empties and what it keeps. The tests run once for each database engine, because each
/// engine deletes rows, follows foreign keys and names schemas in its own way.
/// </summary>
/// <param name="containerHost">The host of the shared database servers.</param>
public abstract class DatabaseResetTestCase<TBuilder, TContainer>(IntegrationTestContainerHost containerHost) : BaseUnitTestCase
    where TBuilder : IContainerBuilder<TBuilder, TContainer, IContainerConfiguration>, new()
    where TContainer : IContainer, IDatabaseContainer
{
    private readonly List<IAsyncDisposable> _databases = [];

    private protected abstract IDbAdapter Adapter { get; }

    private protected abstract DbProviderFactory ProviderFactory { get; }

    private protected abstract ITestContainerWithConnectionString SelectServer(IntegrationTestContainerHost host);

    private protected abstract void UseDatabase(DbContextOptionsBuilder options, string connectionString, Table? historyTable);

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var database in _databases)
        {
            await database.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task WithoutAnOverrideTheResetEmptiesEveryTableAndStartsTheIdentityValuesAgain()
    {
        // Arrange
        var database = await CreateDatabaseAsync();
        await AddCustomerAsync(database);

        // Act
        await database.ResetAsync();

        // Assert
        (await CountRowsAsync(database)).ShouldBe(new RowCounts(Continents: 0, Countries: 0, Customers: 0));
        (await AddContinentAsync(database)).ShouldBe(1);
    }

    [Fact]
    public async Task AKeptTableKeepsItsRowsWhenATableWithAForeignKeyToItIsEmptied()
    {
        // Arrange
        var database = await CreateDatabaseAsync(["Continents", "Countries"]);
        await AddCustomerAsync(database);

        // Act
        await database.ResetAsync();

        // Assert
        (await CountRowsAsync(database)).ShouldBe(new RowCounts(Continents: 1, Countries: 2, Customers: 0));
    }

    [Fact]
    public async Task TheIdentityValuesStartAgainOnlyInTheTablesThatAreEmptied()
    {
        // Arrange
        var database = await CreateDatabaseAsync(["Continents", "Countries"]);
        await AddCustomerAsync(database);
        await database.ResetAsync();

        // Act
        var customerId = await AddCustomerAsync(database);
        var continentId = await AddContinentAsync(database);

        // Assert
        customerId.ShouldBe(1);
        continentId.ShouldBe(2);
    }

    [Fact]
    public async Task AKeptTableWithAForeignKeyToAnEmptiedTableStopsTheResetBeforeItEmptiesATable()
    {
        // Arrange
        var database = await CreateDatabaseAsync(["Countries"]);
        await AddCustomerAsync(database);

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(database.ResetAsync);

        // Assert
        exception.Message.ShouldContain("Countries' has the foreign key 'FK_Countries_Continents' to '");
        exception.Message.ShouldNotContain("FK_Customers_Countries");
        (await CountRowsAsync(database)).ShouldBe(new RowCounts(Continents: 1, Countries: 2, Customers: 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AppliedMigrations")]
    public async Task AnApplicationThatMigratesItselfCanStartAgainAfterAReset(string? historyTable)
    {
        // Arrange
        var database = await CreateDatabaseAsync(historyTable: historyTable is null ? null : new Table(historyTable));
        await database.ResetAsync();

        // Act
        var appliedMigrations = await StartNextHostAsync(database);

        // Assert
        appliedMigrations.ShouldHaveSingleItem();
        (await CountRowsAsync(database)).Countries.ShouldBe(0);
    }

    [Fact]
    public async Task TheResetOfOneScopeDoesNotTouchTheDatabaseOfAnotherScopeWhenTablesAreKept()
    {
        // Arrange
        var resetDatabase = await CreateDatabaseAsync(["Continents", "Countries"]);
        var otherDatabase = await CreateDatabaseAsync(["Continents", "Countries"]);
        await AddCustomerAsync(resetDatabase);
        await AddCustomerAsync(otherDatabase);

        // Act
        await resetDatabase.ResetAsync();

        // Assert
        (await CountRowsAsync(resetDatabase)).Customers.ShouldBe(0);
        (await CountRowsAsync(otherDatabase)).Customers.ShouldBe(1);
    }

    [Fact]
    public async Task TheResetTimeoutStopsAResetThatWaitsForALock()
    {
        // Arrange
        var database = await CreateDatabaseAsync(resetTimeout: TimeSpan.FromSeconds(1));
        await AddCustomerAsync(database);
        await using var services = database.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(CancellationToken);
        await dbContext.Customers.ExecuteUpdateAsync(customers => customers.SetProperty(customer => customer.Name, "locked"), CancellationToken);

        // Act
        var reset = database.ResetAsync().WaitAsync(TimeSpan.FromSeconds(20), CancellationToken);

        // Assert
        await Should.ThrowAsync<DbException>(reset);
    }

    private protected async Task<ProbeDatabase> CreateDatabaseAsync(
        IReadOnlyCollection<Table>? tablesToKeep = null,
        TimeSpan? resetTimeout = null,
        Table? historyTable = null)
    {
        var server = SelectServer(containerHost);
        await containerHost.EnsureStartedAsync(server);

        var scopeId = $"reset_{Guid.NewGuid().ToString("N")[..12]}";
        var databaseOwner = ((ITestContainerScopeProvider)server).CreateScope(scopeId);
        await databaseOwner.InitializeAsync();
        _databases.Add(databaseOwner);

#pragma warning disable CA2000 // The fixture never starts a container, so it has nothing to dispose.
        var container = new ResetProbeContainer<TBuilder, TContainer>(server.ConnectionString, Adapter, ProviderFactory)
        {
            KeptTables = tablesToKeep,
            TimeLimit = resetTimeout,
        };
#pragma warning restore CA2000
        var view = (ITestDatabaseContainer)container.CreateScope(scopeId);
        var database = new ProbeDatabase(view, options => UseDatabase(options, view.ConnectionString, historyTable));
        await database.MigrateAsync();
        return database;
    }

    private protected static async Task<int> AddCustomerAsync(ProbeDatabase database)
    {
        await using var services = database.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>();
        var customer = new Customer { Name = "Customer", CountryId = 2 };
        dbContext.Customers.Add(customer);
        await dbContext.SaveChangesAsync(CancellationToken);
        return customer.Id;
    }

    private static async Task<int> AddContinentAsync(ProbeDatabase database)
    {
        await using var services = database.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>();
        var continent = new ResetProbeDbContext.Continent { Name = "Asia" };
        dbContext.Continents.Add(continent);
        await dbContext.SaveChangesAsync(CancellationToken);
        return continent.Id;
    }

    private protected static async Task<RowCounts> CountRowsAsync(ProbeDatabase database)
    {
        await using var services = database.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>();
        return new RowCounts(
            await dbContext.Continents.CountAsync(CancellationToken),
            await dbContext.Countries.CountAsync(CancellationToken),
            await dbContext.Customers.CountAsync(CancellationToken));
    }

    private protected static async Task<IEnumerable<string>> StartNextHostAsync(ProbeDatabase database)
    {
        await using var services = database.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>();
        await dbContext.Database.MigrateAsync(CancellationToken);
        return await dbContext.Database.GetAppliedMigrationsAsync(CancellationToken);
    }

    private protected sealed record RowCounts(int Continents, int Countries, int Customers);

    /// <summary>
    /// The database of one scope, with the hosts that an application builds on it.
    /// </summary>
    private protected sealed class ProbeDatabase(ITestDatabaseContainer container, Action<DbContextOptionsBuilder> configure)
    {
        public ServiceProvider CreateServices() =>
            new ServiceCollection().AddDbContext<ResetProbeDbContext>(configure).BuildServiceProvider();

        public async Task MigrateAsync()
        {
            await using var services = CreateServices();
            await using var scope = services.CreateAsyncScope();
            await container.MigrateDatabaseAsync(scope.ServiceProvider, CancellationToken);
        }

        public async Task ResetAsync()
        {
            await using var services = CreateServices();
            await container.ResetAsync(services, CancellationToken);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var services = CreateServices();
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>().Database.ExecuteSqlRawAsync(sql, CancellationToken);
        }

        public async Task<int> CountAsync(string table)
        {
            await using var services = CreateServices();
            await using var scope = services.CreateAsyncScope();
#pragma warning disable EF1002 // The table is a constant in the test, and a name cannot be a parameter.
            return await scope.ServiceProvider.GetRequiredService<ResetProbeDbContext>().Database
                .SqlQueryRaw<int>($"SELECT CAST(COUNT(*) AS INT) AS \"Value\" FROM {table}")
                .SingleAsync(CancellationToken);
#pragma warning restore EF1002
        }
    }
}
