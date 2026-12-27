using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Proves the SQL Server outbox works against a model whose outbox table and columns are renamed after
/// <c>ApplySqlServerOutbox</c> (as a custom mapping would), instead of assuming the default identifiers: the database
/// builds the pending-message index over the renamed columns, and the relay fetches and marks messages on that table.
/// </summary>
public sealed class SqlServerRenamedOutboxIntegrationTests(RenamedSqlServerOutboxHostFixture fixture) : BaseUnitTestCase, IClassFixture<RenamedSqlServerOutboxHostFixture>
{
    [Fact]
    public async Task EnsureCreatedBuildsThePendingIndexOverTheRenamedColumns()
    {
        // Arrange
        await using var scope = fixture.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RenamedSqlServerOutboxDbContext>();

        // Act
        var predicate = await context.Database
            .SqlQuery<string>($"SELECT filter_definition AS Value FROM sys.indexes WHERE name = 'IX_OutboxMessages_OccurredOnUtc_Id'")
            .SingleAsync(CancellationToken);

        // Assert
        predicate.ShouldBe("([processed_on_utc] IS NULL AND [failed_on_utc] IS NULL)");
    }

    [Fact]
    public async Task RelayFetchesAndMarksMessagesOnARenamedOutboxTable()
    {
        // Arrange
        var message = new OutboxMessage
        {
            Type = "TestMessage",
            Content = "{}",
            OccurredOnUtc = DateTimeOffset.UtcNow,
            Destination = OutboxDestination.DomainEvent,
        };
        await using (var seedScope = fixture.Services.CreateAsyncScope())
        {
            var seedContext = seedScope.ServiceProvider.GetRequiredService<RenamedSqlServerOutboxDbContext>();
            seedContext.OutboxMessages.Add(message);
            await seedContext.SaveChangesAsync(CancellationToken);
        }

        await using var relayScope = fixture.Services.CreateAsyncScope();
        var store = new SqlServerOutboxStore<RenamedSqlServerOutboxDbContext>(
            relayScope.ServiceProvider.GetRequiredService<RenamedSqlServerOutboxDbContext>(),
            TimeProvider.System);
        var dispatched = new List<OutboxMessageData>();

        // Act
        var processed = await store.RelayBatchAsync((data, _) =>
        {
            dispatched.Add(data);
            return Task.FromResult<string?>(null);
        }, CancellationToken);

        // Assert
        processed.ShouldBe(1);
        dispatched.ShouldHaveSingleItem().Id.ShouldBe(message.Id);
        await using var verifyScope = fixture.Services.CreateAsyncScope();
        var verify = verifyScope.ServiceProvider.GetRequiredService<RenamedSqlServerOutboxDbContext>();
        (await verify.OutboxMessages.AsNoTracking().SingleAsync(CancellationToken)).ProcessedOnUtc.ShouldNotBeNull();
    }
}
