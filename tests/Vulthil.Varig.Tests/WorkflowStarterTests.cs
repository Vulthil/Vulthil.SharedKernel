using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Varig.Storage;
using Vulthil.xUnit;

namespace Vulthil.Varig.Tests;

/// <summary>
/// Pins <see cref="IWorkflowStarter"/> to the unit of work: a run that a command starts is stored with the command's
/// save, through the shared outbox, and exists only after the relay dispatches a start that committed.
/// </summary>
public sealed class WorkflowStarterTests : BaseUnitTestCase
{
    [Fact]
    public async Task ARunThatACommandStartsIsCreatedWhenTheRelayDispatchesTheSavedStart()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        WorkflowRun expected;
        await using (var scope = application.Workflows.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            context.Orders.Add(new OrderRecord("order-1"));
            scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<OrderWorkflow>("order-1", new OrderInput("order-1"));
            expected = scope.ServiceProvider.GetRequiredService<IWorkflowRunFactory>().CreateRun<OrderWorkflow>("order-1", new OrderInput("order-1"));
            await context.SaveChangesAsync(CancellationToken);
        }

        var runBeforeTheRelay = await application.FindRunAsync("order-1", CancellationToken);

        // Act
        var relayed = await application.RelayAsync(CancellationToken);

        // Assert
        runBeforeTheRelay.ShouldBeNull();
        relayed.ShouldBe(1);
        (await application.FindRunAsync("order-1", CancellationToken)).ShouldBe(expected);
    }

    [Fact]
    public async Task ARunIsCreatedAsOfTheCommandSoAnEventPublishedBeforeTheRelayReachesIt()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        await using (var scope = application.Workflows.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<OrderWorkflow>("order-1", new OrderInput("order-1"));
            await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().SaveChangesAsync(CancellationToken);
        }

        application.Workflows.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        await application.Workflows.Client.PublishEventAsync("order-1", new PaymentReceived("payment-1", "order-1", 12m), CancellationToken);
        application.Workflows.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        // Act
        await application.RelayAsync(CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
    }

    [Fact]
    public async Task AStartThatTheCommandNeverSavesCreatesNoRun()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        await using (var scope = application.Workflows.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<OrderWorkflow>("order-1", new OrderInput("order-1"));
        }

        // Act
        var relayed = await application.RelayAsync(CancellationToken);

        // Assert
        relayed.ShouldBe(0);
        (await application.FindRunAsync("order-1", CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task AStartInATransactionThatRollsBackCreatesNoRun()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        await using (var scope = application.Workflows.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
            await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
            context.Orders.Add(new OrderRecord("order-1"));
            scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<OrderWorkflow>("order-1", new OrderInput("order-1"));
            await context.SaveChangesAsync(CancellationToken);
            await transaction.RollbackAsync(CancellationToken);
        }

        // Act
        var relayed = await application.RelayAsync(CancellationToken);

        // Assert
        relayed.ShouldBe(0);
        (await application.FindRunAsync("order-1", CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task AStartOfAnUnregisteredWorkflowFailsInTheCommandAndAddsNothingToTheOutbox()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        await using var scope = application.Workflows.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();

        // Act
        var start = () => scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<UnregisteredWorkflow>("order-1", new OrderInput("order-1"));

        // Assert
        start.ShouldThrow<InvalidOperationException>();
        await context.SaveChangesAsync(CancellationToken);
        (await context.OutboxMessages.CountAsync(CancellationToken)).ShouldBe(0);
    }
}
