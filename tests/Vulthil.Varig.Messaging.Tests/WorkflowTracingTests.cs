using System.Collections.Concurrent;
using System.Diagnostics;
using Varig;
using Vulthil.xUnit;

namespace Vulthil.Varig.Messaging.Tests;

/// <summary>
/// Pins the traces on the bus: a message that a run sends reaches the transport inside Varig's send span, in the trace
/// that started the run, and the execution that takes an event from a queue links to the trace that received it.
/// </summary>
public sealed class WorkflowTracingTests : BaseUnitTestCase
{
    [Fact]
    public async Task AMessageThatARunSendsReachesTheTransportInsideTheSendSpanOfTheRunsTrace()
    {
        // Arrange
        using var activities = new VarigActivities();
        await using var application = BusApplication.Create();
        Activity? publishing = null;
        application.Harness.Handle<ShipOrder>(_ =>
        {
            publishing = Activity.Current;
            return Task.CompletedTask;
        });
        ActivityContext start;
        using (var activity = new Activity("place order"))
        {
            activity.Start();
            start = activity.Context;
            await application.Workflows.Client.StartAsync<ShippingWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        }

        // Act
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        var send = publishing.ShouldNotBeNull();
        send.OperationName.ShouldBe("send ShipOrder");
        send.TraceId.ShouldBe(start.TraceId);
    }

    [Fact]
    public async Task TheExecutionThatTakesAnEventFromTheQueueLinksToTheTraceThatReceivedIt()
    {
        // Arrange
        using var activities = new VarigActivities();
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<PaymentWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        ActivityContext receive;
        using (var activity = new Activity("receive payment"))
        {
            activity.Start();
            receive = activity.Context;
            await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        }

        // Act
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        activities.Stopped.ShouldContain(activity =>
            activity.OperationName == "execute PaymentWorkflow"
            && activity.Links.Any(link => link.Context.TraceId == receive.TraceId));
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
