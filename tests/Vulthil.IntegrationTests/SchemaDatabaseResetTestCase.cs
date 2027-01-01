using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Respawn.Graph;
using Vulthil.IntegrationTests.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// The reset tests for the engines that have schemas inside a database: PostgreSQL and SQL Server.
/// </summary>
/// <param name="containerHost">The host of the shared database servers.</param>
public abstract class SchemaDatabaseResetTestCase<TBuilder, TContainer>(IntegrationTestContainerHost containerHost)
    : DatabaseResetTestCase<TBuilder, TContainer>(containerHost)
    where TBuilder : IContainerBuilder<TBuilder, TContainer, IContainerConfiguration>, new()
    where TContainer : IContainer, IDatabaseContainer
{
    [Fact]
    public async Task ANameWithASchemaKeepsOnlyTheTableOfThatSchema()
    {
        // Arrange
        var database = await CreateDatabaseAsync([new Table(ResetProbeDbContext.LookupSchema, "Countries")]);

        // Act
        await database.ResetAsync();

        // Assert
        (await CountRowsAsync(database)).Countries.ShouldBe(0);
        (await database.CountAsync(""" "lookup"."Countries" """)).ShouldBe(1);
    }

    [Fact]
    public async Task ANameWithoutASchemaKeepsTheTablesOfEverySchema()
    {
        // Arrange
        var database = await CreateDatabaseAsync(["Continents", "Countries"]);

        // Act
        await database.ResetAsync();

        // Assert
        (await CountRowsAsync(database)).Countries.ShouldBe(2);
        (await database.CountAsync(""" "lookup"."Countries" """)).ShouldBe(1);
    }

    [Theory]
    [InlineData("AppliedMigrations")]
    [InlineData("__EFMigrationsHistory")]
    public async Task AnApplicationWithItsMigrationsHistoryInASchemaCanStartAgainAfterAReset(string historyTable)
    {
        // Arrange
        var database = await CreateDatabaseAsync(historyTable: new Table("history", historyTable));
        await database.ResetAsync();

        // Act
        var appliedMigrations = await StartNextHostAsync(database);

        // Assert
        appliedMigrations.ShouldHaveSingleItem();
        (await CountRowsAsync(database)).Countries.ShouldBe(0);
    }
}
