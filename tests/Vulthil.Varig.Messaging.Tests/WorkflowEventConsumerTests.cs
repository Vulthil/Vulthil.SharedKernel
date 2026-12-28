using Varig;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.xUnit;

namespace Vulthil.Varig.Messaging.Tests;

/// <summary>
/// Pins the consumer of <see cref="WorkflowEventQueueConfiguratorExtensions.AddWorkflowEvent{TEvent}"/>: an event wakes
/// the workflow that waits for it once per message id, or starts the workflow that is registered to start on it, a store
/// failure is tried again, and a malformed event fails at once.
/// </summary>
public sealed class WorkflowEventConsumerTests : BaseUnitTestCase
{
    [Fact]
    public async Task AnEventFromTheQueueWakesTheWorkflowThatWaitsForIt()
    {
        // Arrange
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<PaymentWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
    }

    [Fact]
    public async Task AnEventThatStartsAWorkflowStartsItAndReachesItsWait()
    {
        // Arrange
        await using var application = BusApplication.Create(configureVarig: StartPaymentWorkflowOnPayment);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
    }

    [Fact]
    public async Task AnEventThatStartsAWorkflowButHasTheIdOfAnotherWorkflowFailsAtOnce()
    {
        // Arrange
        await using var application = BusApplication.Create(configureVarig: StartPaymentWorkflowOnPayment);
        await application.Workflows.StartAsync<ShippingWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(1);
        application.Harness.Published<Fault<PaymentReceived>>().ShouldHaveSingleItem().Message.ExceptionType
            .ShouldBe(typeof(ArgumentException).FullName);
    }

    [Fact]
    public async Task ARedeliveredEventWakesNoSecondWait()
    {
        // Arrange
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<TwoPaymentsWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetRunAsync("order-1", CancellationToken)).Status.ShouldBe(WorkflowStatus.Parked);
    }

    [Fact]
    public async Task AnEventWithAnotherMessageIdWakesTheNextWait()
    {
        // Arrange
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<TwoPaymentsWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 30m), "payment-2", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12 and 30");
    }

    [Fact]
    public async Task AnEventForACanceledRunIsConsumedAndWakesNothing()
    {
        // Arrange
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<PaymentWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        await application.Workflows.CancelAsync("order-1", cancellationToken: CancellationToken);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(1);
        application.Harness.Published<Fault<PaymentReceived>>().ShouldBeEmpty();
        (await application.Workflows.GetRunAsync("order-1", CancellationToken)).Status.ShouldBe(WorkflowStatus.Canceled);
    }

    [Fact]
    public async Task AMalformedEventFailsAtOnceAndPublishesAFault()
    {
        // Arrange
        await using var application = BusApplication.Create();

        // Act
        await application.PublishAsync(new PaymentReceived(OrderId: null, 12m), "payment-1", CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(1);
        application.Harness.Published<Fault<PaymentReceived>>().ShouldHaveSingleItem().Message.ExceptionType
            .ShouldBe(typeof(ArgumentException).FullName);
    }

    [Fact]
    public async Task AStoreFailureIsTriedAgainUntilTheEventWakesTheWorkflow()
    {
        // Arrange
        await using var application = BusApplication.Create();
        await application.Workflows.StartAsync<PaymentWorkflow>("order-1", new OrderInput("order-1"), CancellationToken);
        application.Client.FailNextReceives(2);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);
        await application.Workflows.RunUntilIdleAsync(CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(3);
        (await application.Workflows.GetResultAsync<string>("order-1", CancellationToken)).ShouldBe("paid 12");
        application.Harness.Published<Fault<PaymentReceived>>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStoreFailureThatOutlastsTenRetriesFailsTheDelivery()
    {
        // Arrange
        await using var application = BusApplication.Create();
        application.Client.FailNextReceives(int.MaxValue);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(11);
        application.Harness.Published<Fault<PaymentReceived>>().ShouldHaveSingleItem().Message.ExceptionType
            .ShouldBe(typeof(InvalidOperationException).FullName);
    }

    [Fact]
    public async Task ARetryPolicyOfTheApplicationSetsHowOftenAStoreFailureIsTriedAgain()
    {
        // Arrange
        await using var application = BusApplication.Create(configureRetry: retry => retry.Immediate(3));
        application.Client.FailNextReceives(int.MaxValue);

        // Act
        await application.PublishAsync(new PaymentReceived("order-1", 12m), "payment-1", CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(4);
    }

    [Fact]
    public async Task ARetryPolicyOfTheApplicationStillFailsAMalformedEventAtOnce()
    {
        // Arrange
        await using var application = BusApplication.Create(configureRetry: retry => retry.Immediate(3));

        // Act
        await application.PublishAsync(new PaymentReceived(OrderId: null, 12m), "payment-1", CancellationToken);

        // Assert
        application.Client.ReceiveCalls.ShouldBe(1);
        application.Harness.Published<Fault<PaymentReceived>>().ShouldHaveSingleItem();
    }

    private static void StartPaymentWorkflowOnPayment(VarigBuilder varig) =>
        varig.StartOnEvent<PaymentReceived, PaymentWorkflow>(payment => payment.OrderId!, payment => new OrderInput(payment.OrderId!));
}
