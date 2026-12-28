using Microsoft.Extensions.DependencyInjection;
using Orders.Application.Checkout;
using Orders.Application.Payments;
using Orders.Application.Shipping;
using Orders.Domain.Orders;
using Orders.Domain.Orders.Events;
using Orders.Tests.Fixtures;
using Shouldly;
using Varig;
using Varig.Testing;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;
using Vulthil.xUnit;

namespace Orders.Tests.Unit;

/// <summary>
/// Runs the saga in memory with the registration of the service. The clock moves only when a test moves it, so the days
/// of a checkout pass at once.
/// </summary>
public sealed class CheckoutSagaTests : BaseUnitTestCase
{
    private const string PaymentId = "payment-1";

    private readonly Guid _orderId = Guid.NewGuid();
    private readonly InMemoryPaymentProvider _paymentProvider = new();

    public CheckoutSagaTests()
    {
        SetUpCompleteCheckout(Result.Success());
        GetMock<ICommandHandler<CancelCheckoutCommand, Result>>()
            .Setup(handler => handler.HandleAsync(new CancelCheckoutCommand(_orderId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
    }

    private string WorkflowId => _orderId.ToString();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_order_that_is_checked_out_and_paid_ships_whichever_event_comes_first(bool paymentFirst)
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        if (paymentFirst)
        {
            await PayAsync(host);
            await CheckOutAsync(host);
        }
        else
        {
            await CheckOutAsync(host);
            await PayAsync(host);
        }

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Shipped);
        host.SentMessages.ShouldHaveSingleItem().Message.ShouldBe(new CreateShipment(_orderId, "Ada Lovelace"));
        _paymentProvider.Refunds.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_checkout_that_the_customer_cancels_ends_without_a_shipment()
    {
        // Arrange
        await using var host = CreateHost();
        await CheckOutAsync(host);

        // Act
        await CancelAsync(host);
        await host.AdvanceTimeAsync(CheckoutSaga.LatePaymentPeriod, CancellationToken);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Canceled);
        VerifyCheckoutCanceled(Times.Once());
        host.SentMessages.ShouldBeEmpty();
        _paymentProvider.Refunds.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_payment_that_comes_after_the_cancellation_is_given_back()
    {
        // Arrange
        await using var host = CreateHost();
        await CheckOutAsync(host);
        await CancelAsync(host);

        // Act
        await PayAsync(host);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Canceled);
        _paymentProvider.Refunds.ShouldHaveSingleItem().PaymentId.ShouldBe(PaymentId);
        host.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_cancellation_that_overtakes_the_checkout_ends_the_saga()
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        await CancelAsync(host);
        await CheckOutAsync(host);
        await host.AdvanceTimeAsync(CheckoutSaga.LatePaymentPeriod, CancellationToken);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Canceled);
        host.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_checkout_that_is_not_paid_in_time_expires()
    {
        // Arrange
        await using var host = CreateHost();
        await CheckOutAsync(host);

        // Act
        await host.AdvanceTimeAsync(CheckoutSaga.PaymentPeriod, CancellationToken);
        await host.AdvanceTimeAsync(CheckoutSaga.LatePaymentPeriod, CancellationToken);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Expired);
        VerifyCheckoutCanceled(Times.Once());
        host.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_payment_for_an_order_that_is_never_checked_out_is_given_back()
    {
        // Arrange
        await using var host = CreateHost();
        await PayAsync(host);

        // Act
        await host.AdvanceTimeAsync(CheckoutSaga.PaymentPeriod, CancellationToken);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Expired);
        _paymentProvider.Refunds.ShouldHaveSingleItem().PaymentId.ShouldBe(PaymentId);
    }

    [Fact]
    public async Task A_saga_that_cannot_complete_the_checkout_gives_the_money_back_and_fails()
    {
        // Arrange
        await using var host = CreateHost();
        SetUpCompleteCheckout(Result.Failure(OrderErrors.NoOpenCheckout(_orderId)));
        await CheckOutAsync(host);
        await PayAsync(host);

        // Act
        for (var retry = 1; retry < 10; retry++)
        {
            await host.AdvanceTimeAsync(TimeSpan.FromMinutes(10), CancellationToken);
        }

        // Assert
        var run = await host.GetRunAsync(WorkflowId, CancellationToken);
        run.Status.ShouldBe(WorkflowStatus.Failed);
        _paymentProvider.Refunds.ShouldHaveSingleItem().PaymentId.ShouldBe(PaymentId);
        host.SentMessages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_crash_after_the_refund_repeats_it_with_the_same_idempotency_key()
    {
        // Arrange
        await using var host = CreateHost();
        await PayAsync(host);
        host.SimulateCrash("refund", CrashPoint.BeforeSave);

        // Act
        await host.AdvanceTimeAsync(CheckoutSaga.PaymentPeriod, CancellationToken);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Expired);
        _paymentProvider.Refunds.ShouldBe([new(PaymentId, $"{WorkflowId}:refund"), new(PaymentId, $"{WorkflowId}:refund")]);
    }

    [Fact]
    public async Task A_crash_after_the_checkout_is_completed_completes_it_again_and_sends_one_shipment()
    {
        // Arrange
        await using var host = CreateHost();
        await CheckOutAsync(host);
        host.SimulateCrash("complete-checkout", CrashPoint.BeforeSave);

        // Act
        await PayAsync(host);

        // Assert
        (await GetOutcomeAsync(host)).ShouldBe(CheckoutOutcome.Shipped);
        GetMock<ICommandHandler<CompleteCheckoutCommand, Result>>()
            .Verify(handler => handler.HandleAsync(new CompleteCheckoutCommand(_orderId), It.IsAny<CancellationToken>()), Times.Exactly(2));
        host.SentMessages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_payment_that_the_broker_delivers_twice_counts_once()
    {
        // Arrange
        await using var host = CreateHost();
        await PayAsync(host);

        // Act
        await PayAsync(host);

        // Assert
        (await host.GetRunAsync(WorkflowId, CancellationToken)).Status.ShouldBe(WorkflowStatus.Parked);
        (await host.GetJournalAsync(WorkflowId, CancellationToken)).Count(entry => entry.EventId is not null).ShouldBe(1);
    }

    private WorkflowTestHost CreateHost() => WorkflowTestHost.Create(
        varig => varig.AddCheckoutSaga(),
        services => services
            .AddSingleton<IPaymentProvider>(_paymentProvider)
            .AddSingleton(GetMock<ICommandHandler<CompleteCheckoutCommand, Result>>().Object)
            .AddSingleton(GetMock<ICommandHandler<CancelCheckoutCommand, Result>>().Object));

    private Task CheckOutAsync(WorkflowTestHost host) =>
        host.ReceiveEventAsync(new OrderCheckedOutDomainEvent(new OrderId(_orderId), "Ada Lovelace"), messageId: "checkout-1", CancellationToken);

    private Task PayAsync(WorkflowTestHost host) =>
        host.ReceiveEventAsync(new PaymentReceived(PaymentId, _orderId, 499m), messageId: PaymentId, CancellationToken);

    private Task CancelAsync(WorkflowTestHost host) =>
        host.ReceiveEventAsync(new CheckoutCancellationRequestedDomainEvent(new OrderId(_orderId)), messageId: "cancellation-1", CancellationToken);

    private Task<CheckoutOutcome> GetOutcomeAsync(WorkflowTestHost host) =>
        host.GetResultAsync<CheckoutOutcome>(WorkflowId, CancellationToken);

    private void SetUpCompleteCheckout(Result result) =>
        GetMock<ICommandHandler<CompleteCheckoutCommand, Result>>()
            .Setup(handler => handler.HandleAsync(new CompleteCheckoutCommand(_orderId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private void VerifyCheckoutCanceled(Times times) =>
        GetMock<ICommandHandler<CancelCheckoutCommand, Result>>()
            .Verify(handler => handler.HandleAsync(new CancelCheckoutCommand(_orderId), It.IsAny<CancellationToken>()), times);
}
