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

    /// <summary>
    /// Starts SQL Server at most three times inside the container. SQL Server 2025 crashes at random about one second
    /// after its first start (https://github.com/microsoft/mssql-docker/issues/974). The crash leaves half-written files
    /// in <c>.system</c>, and every later start crashes on them, so the script moves that folder away first.
    /// </summary>
    /// <remarks>
    /// Remove this script and the <c>WithEntrypoint</c> call when the image is <c>2025-CU12</c> or newer: that update
    /// has the fix.
    /// </remarks>
    private const string StartAgainAfterCrash =
        "for start in 1 2 3; do " +
        "/opt/mssql/bin/launch_sqlservr.sh /opt/mssql/bin/sqlservr && exit 0; " +
        "mv /var/opt/mssql/.system /var/opt/mssql/.system-crash-$start; " +
        "done; exit 1";

    private readonly MsSqlBuilder _builder = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-CU11-ubuntu-24.04")
        .WithEntrypoint("/bin/bash", "-c", StartAgainAfterCrash);

    protected override MsSqlBuilder Configure() => _builder;

    protected override IDbAdapter DbAdapter => Respawn.DbAdapter.SqlServer;
    public override DbProviderFactory DbProviderFactory => SqlClientFactory.Instance;
    public override string ConnectionStringKey => ConnectionStringKeyName;
}
