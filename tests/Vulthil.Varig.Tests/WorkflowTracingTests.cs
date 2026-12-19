using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Varig;
using Vulthil.SharedKernel.Application.Messaging.DomainEvents;
using Vulthil.SharedKernel.Events;
using Vulthil.xUnit;

namespace Vulthil.Varig.Tests;

/// <summary>
/// Pins the traces of the shared-kernel starts and wakes: a run that a command or a domain event starts runs in the
/// trace that started it, also after the outbox relay, and the execution that takes a domain event links to the trace
/// that dispatched the event.
/// </summary>
public sealed class WorkflowTracingTests : BaseUnitTestCase
{
    [Fact]
    public async Task ARunThatACommandStartsRunsInTheTraceOfTheCommandAfterTheRelay()
    {
        // Arrange
        using var activities = new VarigActivities();
        await using var application = await KernelApplication.StartAsync(configure: null, CancellationToken);
        ActivityContext command;
        using (var activity = new Activity("place order"))
        {
            activity.Start();
            command = activity.Context;
            await using var scope = application.Workflows.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IWorkflowStarter>().Start<OrderWorkflow>("order-1", new OrderInput("order-1"));
            await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().SaveChangesAsync(CancellationToken);
        }

        // Act
        await application.RelayAsync(CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        activities.Stopped.ShouldContain(activity =>
            activity.OperationName == "execute OrderWorkflow"
            && activity.TraceId == command.TraceId
            && activity.ParentSpanId == command.SpanId);
    }

    [Fact]
    public async Task ARunThatADomainEventStartsRunsInTheTraceThatDispatchedTheEvent()
    {
        // Arrange
        using var activities = new VarigActivities();
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel.StartOn<OrderPlaced, InvoiceWorkflow>(placed => placed.OrderId, placed => new OrderInput(placed.OrderId)),
            CancellationToken);
        ActivityContext dispatch;
        using (var activity = new Activity("dispatch order placed"))
        {
            activity.Start();
            dispatch = activity.Context;
            await PublishAsync(application, new OrderPlaced("order-7"));
        }

        // Act
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        activities.Stopped.ShouldContain(activity =>
            activity.OperationName == "execute InvoiceWorkflow" && activity.TraceId == dispatch.TraceId);
    }

    [Fact]
    public async Task TheExecutionThatTakesADomainEventLinksToTheTraceThatDispatchedTheEvent()
    {
        // Arrange
        using var activities = new VarigActivities();
        await using var application = await KernelApplication.StartAsync(
            kernel => kernel.WakeOn<PaymentReceived>(payment => payment.PaymentId),
            CancellationToken);
        await application.Workflows.StartAsync<OrderWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        ActivityContext dispatch;
        using (var activity = new Activity("dispatch payment received"))
        {
            activity.Start();
            dispatch = activity.Context;
            await PublishAsync(application, new PaymentReceived("payment-1", "order-1", 12m));
        }

        // Act
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        activities.Stopped.ShouldContain(activity =>
            activity.OperationName == "execute OrderWorkflow"
            && activity.Links.Any(link => link.Context.TraceId == dispatch.TraceId));
    }

    private static async Task PublishAsync(KernelApplication application, IDomainEvent domainEvent)
    {
        await using var scope = application.Workflows.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDomainEventPublisher>().PublishAsync(domainEvent, CancellationToken);
    }

    /// <summary>
    /// Records every span of Varig's activity source that stops while it is alive. The listener is process-wide, so a
    /// test finds its own spans by the trace that it started.
    /// </summary>
    private sealed class VarigActivities : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ActivityListener _listener;

        public VarigActivities()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == VarigTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyCollection<Activity> Stopped => _stopped;

        public void Dispose() => _listener.Dispose();
    }
}
