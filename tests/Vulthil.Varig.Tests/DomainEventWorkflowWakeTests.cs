using Microsoft.Extensions.DependencyInjection;
using Varig;
using Vulthil.SharedKernel.Application.Messaging.DomainEvents;
using Vulthil.xUnit;

namespace Vulthil.Varig.Tests;

/// <summary>
/// Pins <see cref="SharedKernelBuilder.WakeOn{TDomainEvent}"/>: a dispatched domain event wakes the workflow that waits
/// for it, or starts the workflow that is registered to start on it, once per event id however often the outbox dispatches
/// the event.
/// </summary>
public sealed class DomainEventWorkflowWakeTests : BaseUnitTestCase
{
    [Fact]
    public async Task ADomainEventWakesTheWorkflowThatWaitsForIt()
    {
        // Arrange
        await using var application = await StartAsync();
        await application.Workflows.StartAsync<OrderWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Act
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
    }

    [Fact]
    public async Task ADomainEventThatStartsAWorkflowStartsItAndReachesItsWait()
    {
        // Arrange
        await using var application = await StartWithEventStartAsync<OrderWorkflow>();

        // Act
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
    }

    [Fact]
    public async Task ADomainEventThatStartsAWorkflowAndIsDispatchedAgainWakesNoSecondWait()
    {
        // Arrange
        await using var application = await StartWithEventStartAsync<TwoPaymentsWorkflow>();
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));

        // Act
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetRunAsync("order-1", CancellationToken)).Status.ShouldBe(WorkflowStatus.Parked);
    }

    [Fact]
    public async Task ADomainEventThatIsDispatchedAgainWakesNoSecondWait()
    {
        // Arrange
        await using var application = await StartAsync();
        await application.Workflows.StartAsync<TwoPaymentsWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));

        // Act
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetRunAsync("order-1", CancellationToken)).Status.ShouldBe(WorkflowStatus.Parked);
    }

    [Fact]
    public async Task ADomainEventWithAnotherIdWakesTheNextWait()
    {
        // Arrange
        await using var application = await StartAsync();
        await application.Workflows.StartAsync<TwoPaymentsWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));

        // Act
        await PublishAsync(application, new PaymentReceived("payment-2", "order-1", 30m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12 and 30");
    }

    [Fact]
    public async Task ADomainEventForACanceledRunWakesNothing()
    {
        // Arrange
        await using var application = await StartAsync();
        await application.Workflows.StartAsync<OrderWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await application.Workflows.CancelAsync("order-1", cancellationToken: CancellationToken);

        // Act
        await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetRunAsync("order-1", CancellationToken)).Status.ShouldBe(WorkflowStatus.Canceled);
    }

    private static Task<KernelApplication> StartAsync() =>
        KernelApplication.StartAsync(kernel => kernel.WakeOn<PaymentReceived>(payment => payment.PaymentId), CancellationToken);

    private static Task<KernelApplication> StartWithEventStartAsync<TWorkflow>()
        where TWorkflow : Workflow =>
        KernelApplication.StartAsync(
            kernel => kernel.WakeOn<PaymentReceived>(payment => payment.PaymentId),
            varig => varig.StartOnEvent<PaymentReceived, TWorkflow>(payment => payment.OrderId, payment => new OrderInput(payment.OrderId)),
            CancellationToken);

    private static async Task PublishAsync(KernelApplication application, PaymentReceived payment)
    {
        await using var scope = application.Workflows.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDomainEventPublisher>().PublishAsync(payment, CancellationToken);
    }
}
