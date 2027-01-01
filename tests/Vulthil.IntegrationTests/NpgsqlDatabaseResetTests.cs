using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Respawn;
using Respawn.Graph;
using Testcontainers.PostgreSql;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// The database reset tests on PostgreSQL.
/// </summary>
public sealed class NpgsqlDatabaseResetTests(IntegrationTestContainerHost containerHost)
    : SchemaDatabaseResetTestCase<PostgreSqlBuilder, PostgreSqlContainer>(containerHost)
{
    private protected override IDbAdapter Adapter => DbAdapter.Postgres;

    private protected override DbProviderFactory ProviderFactory => NpgsqlFactory.Instance;

    private protected override ITestContainerWithConnectionString SelectServer(IntegrationTestContainerHost host) =>
        host.Containers.OfType<PostgreSqlTestContainer>().Single();

    private protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString, Table? historyTable) =>
        options.UseNpgsql(connectionString, provider =>
        {
            if (historyTable is not null)
            {
                provider.MigrationsHistoryTable(historyTable.Name, historyTable.Schema);
            }
        });

    [Fact]
    public async Task AKeptTableDoesNotStopTheResetWhenAnEmptiedTableHasAForeignKeyWithTheSameName()
    {
        // Arrange
        var database = await CreateDatabaseAsync([new Table("kept", "Groups"), new Table("kept", "Items")]);
        await CreateItemTablesAsync(database, "kept");
        await CreateItemTablesAsync(database, "emptied");

        // Act
        await database.ResetAsync();

        // Assert
        (await database.CountAsync(""" "kept"."Items" """)).ShouldBe(1);
        (await database.CountAsync(""" "emptied"."Items" """)).ShouldBe(0);
    }

    private static Task CreateItemTablesAsync(ProbeDatabase database, string schema) => database.ExecuteAsync(
        $"""
        CREATE SCHEMA "{schema}";
        CREATE TABLE "{schema}"."Groups" ("Id" int PRIMARY KEY);
        CREATE TABLE "{schema}"."Items" ("GroupId" int CONSTRAINT "FK_Items_Groups" REFERENCES "{schema}"."Groups" ("Id"));
        INSERT INTO "{schema}"."Groups" VALUES (1);
        INSERT INTO "{schema}"."Items" VALUES (1);
        """);
}
