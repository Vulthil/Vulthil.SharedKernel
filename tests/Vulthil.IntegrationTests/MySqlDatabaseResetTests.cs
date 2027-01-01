using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Respawn;
using Respawn.Graph;
using Testcontainers.MySql;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// The database reset tests on MySQL.
/// </summary>
public sealed class MySqlDatabaseResetTests(IntegrationTestContainerHost containerHost)
    : DatabaseResetTestCase<MySqlBuilder, MySqlContainer>(containerHost)
{
    private protected override IDbAdapter Adapter => DbAdapter.MySql;

    private protected override DbProviderFactory ProviderFactory => MySqlConnectorFactory.Instance;

    private protected override ITestContainerWithConnectionString SelectServer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<MySqlTestContainer>().Single();

    private protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString, Table? historyTable) =>
        options.UseMySql(connectionString, ServerVersion.Parse("8.4.0-mysql"), provider =>
        {
            if (historyTable is not null)
            {
                provider.MigrationsHistoryTable(historyTable.Name, historyTable.Schema);
            }
        });

    [Fact]
    public async Task TheSchemaOfAKeptTableIsIgnored()
    {
        // Arrange
        var database = await CreateDatabaseAsync([new Table("lookup", "Continents"), new Table("lookup", "Countries")]);
        await AddCustomerAsync(database);

        // Act
        await database.ResetAsync();

        // Assert
        (await CountRowsAsync(database)).ShouldBe(new RowCounts(Continents: 1, Countries: 2, Customers: 0));
    }
}
