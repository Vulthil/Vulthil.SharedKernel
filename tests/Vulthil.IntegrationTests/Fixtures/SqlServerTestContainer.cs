using System.Data.Common;
using Microsoft.Data.SqlClient;
using Respawn;
using Testcontainers.MsSql;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// Shared SQL Server for the provider outbox and inbox tests. The container runs as <c>sa</c>, so per-class scope views
/// can create and drop their own databases on the shared server, mirroring the PostgreSQL fixture.
/// </summary>
internal sealed class SqlServerTestContainer : TestDatabaseContainerFixture<SqlServerOutboxDbContext, MsSqlBuilder, MsSqlContainer>
{
    public const string ConnectionStringKeyName = "sqlserver";

    private readonly MsSqlBuilder _builder = new("mcr.microsoft.com/mssql/server:2025-CU11-ubuntu-24.04");

    protected override MsSqlBuilder Configure() => _builder;

    protected override IDbAdapter DbAdapter => Respawn.DbAdapter.SqlServer;
    public override DbProviderFactory DbProviderFactory => SqlClientFactory.Instance;
    public override string ConnectionStringKey => ConnectionStringKeyName;
}
