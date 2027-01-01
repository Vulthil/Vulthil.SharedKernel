using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Respawn;
using Respawn.Graph;
using Testcontainers.MsSql;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// The database reset tests on SQL Server.
/// </summary>
public sealed class SqlServerDatabaseResetTests(IntegrationTestContainerHost containerHost)
    : SchemaDatabaseResetTestCase<MsSqlBuilder, MsSqlContainer>(containerHost)
{
    private protected override IDbAdapter Adapter => DbAdapter.SqlServer;

    private protected override DbProviderFactory ProviderFactory => SqlClientFactory.Instance;

    private protected override ITestContainerWithConnectionString SelectServer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<SqlServerTestContainer>().Single();

    private protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString, Table? historyTable) =>
        options.UseSqlServer(connectionString, provider =>
        {
            if (historyTable is not null)
            {
                provider.MigrationsHistoryTable(historyTable.Name, historyTable.Schema);
            }
        });
}
