using Microsoft.Extensions.DependencyInjection;
using Varig.Storage;
using Vulthil.SharedKernel.Application.Messaging.DomainEvents;
using Vulthil.xUnit;

namespace Vulthil.Varig.Tests;

/// <summary>
/// Pins <see cref="SharedKernelBuilder.StartOn{TDomainEvent, TWorkflow}"/>: a dispatched domain event starts the
/// workflows registered for it, once per run id however often the outbox dispatches the event.
/// </summary>
public sealed class DomainEventWorkflowStartTests : BaseUnitTestCase
{
    [Fact]
    public async Task ADomainEventStartsTheWorkflowRegisteredForIt()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel.StartOn<OrderPlaced, InvoiceWorkflow>(placed => placed.OrderId, placed => new OrderInput(placed.OrderId)),
            CancellationToken);

        // Act
        await PublishAsync(application, new OrderPlaced("order-7"));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-7", CancellationToken)).ShouldBe("invoiced order-7");
    }

    [Fact]
    public async Task ADomainEventThatIsDispatchedAgainKeepsTheRunItStarted()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel.StartOn<OrderPlaced, InvoiceWorkflow>(placed => placed.OrderId, placed => new OrderInput(placed.OrderId)),
            CancellationToken);
        await PublishAsync(application, new OrderPlaced("order-7"));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);
        var finished = await application.FindRunAsync("order-7", CancellationToken);

        // Act
        await PublishAsync(application, new OrderPlaced("order-7"));

        // Assert
        finished.ShouldNotBeNull().Status.ShouldBe(WorkflowStatus.Completed);
        (await application.FindRunAsync("order-7", CancellationToken)).ShouldBe(finished);
    }

    [Fact]
    public async Task ADomainEventThatIsDispatchedAgainKeepsTheCanceledRun()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel.StartOn<OrderPlaced, OrderWorkflow>(placed => placed.OrderId, placed => new OrderInput(placed.OrderId)),
            CancellationToken);
        await PublishAsync(application, new OrderPlaced("order-7"));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);
        await application.Workflows.CancelAsync("order-7", cancellationToken: CancellationToken);

        // Act
        await PublishAsync(application, new OrderPlaced("order-7"));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.FindRunAsync("order-7", CancellationToken)).ShouldNotBeNull().Status.ShouldBe(WorkflowStatus.Canceled);
    }

    [Fact]
    public async Task ADomainEventStartsEveryWorkflowRegisteredForIt()
    {
        // Arrange
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel
                .StartOn<OrderPlaced, OrderWorkflow>(placed => placed.OrderId, placed => new OrderInput(placed.OrderId))
                .StartOn<OrderPlaced, InvoiceWorkflow>(placed => $"{placed.OrderId}-invoice", placed => new OrderInput(placed.OrderId)),
            CancellationToken);

        // Act
        await PublishAsync(application, new OrderPlaced("order-7"));

        // Assert
        (await application.FindRunAsync("order-7", CancellationToken)).ShouldNotBeNull().WorkflowName.ShouldBe(nameof(OrderWorkflow));
        (await application.FindRunAsync("order-7-invoice", CancellationToken)).ShouldNotBeNull().WorkflowName.ShouldBe(nameof(InvoiceWorkflow));
    }

    private static async Task PublishAsync(KernelApplication application, OrderPlaced domainEvent)
    {
        await using var scope = application.Workflows.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDomainEventPublisher>().PublishAsync(domainEvent, CancellationToken);
    }
}
