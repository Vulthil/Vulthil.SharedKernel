using System.Data.Common;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Respawn;
using Respawn.Graph;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// A database fixture with the reset settings of one test. It never starts a container of its own: it points to a server
/// that already runs, so each test can have other settings without another server.
/// </summary>
internal sealed class ResetProbeContainer<TBuilder, TContainer>(string serverConnectionString, IDbAdapter adapter, DbProviderFactory providerFactory)
    : TestDatabaseContainerFixture<ResetProbeDbContext, TBuilder, TContainer>
    where TBuilder : IContainerBuilder<TBuilder, TContainer, IContainerConfiguration>, new()
    where TContainer : IContainer, IDatabaseContainer
{
    public IReadOnlyCollection<Table>? KeptTables { get; init; }

    public TimeSpan? TimeLimit { get; init; }

    public override string ConnectionString => serverConnectionString;

    public override string ConnectionStringKey => "reset-probe";

    public override DbProviderFactory DbProviderFactory => providerFactory;

    protected override IDbAdapter DbAdapter => adapter;

    protected override IReadOnlyCollection<Table> TablesToKeep => KeptTables ?? base.TablesToKeep;

    protected override TimeSpan? ResetTimeout => TimeLimit ?? base.ResetTimeout;

    protected override TBuilder Configure() => throw new NotSupportedException("The fixture uses a server that already runs.");
}
