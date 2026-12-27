using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit.Fixtures;

[assembly: AssemblyFixture<IntegrationTestContainerHost>]

namespace Vulthil.IntegrationTests.Fixtures;

/// <summary>
/// Assembly-wide container host: one PostgreSQL server, one MySQL server, one SQL Server, one AMQP broker, and one
/// Cosmos emulator for the whole test run. Factories consume them through per-class scopes (a uniquely named database or virtual host
/// per class), so test classes run in parallel against shared containers without interfering. Containers start
/// lazily, so a filtered run only pays for what its factories consume. The broker is RabbitMQ, or LavinMQ when the
/// <c>VULTHIL_TEST_BROKER</c> environment variable is <c>lavinmq</c>.
/// </summary>
public sealed class IntegrationTestContainerHost : ContainerHost
{
    private const string BrokerVariable = "VULTHIL_TEST_BROKER";

    protected override void ConfigureContainers()
    {
        AddContainer<PostgreSqlTestContainer>();
        AddContainer<MySqlTestContainer>();
        AddContainer<SqlServerTestContainer>();
        if (string.Equals(Environment.GetEnvironmentVariable(BrokerVariable), "lavinmq", StringComparison.OrdinalIgnoreCase))
        {
            AddContainer<LavinMqTestContainer>();
        }
        else
        {
            AddContainer<RabbitMqTestContainer>();
        }

        AddContainer<CosmosTestContainer>();
    }
}
