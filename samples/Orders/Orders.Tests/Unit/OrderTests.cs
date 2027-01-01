using Orders.Domain.Orders;
using Orders.Domain.Orders.Events;
using Shouldly;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Orders.Tests.Unit;

public sealed class OrderTests : BaseUnitTestCase
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Place_trims_the_description_and_raises_OrderPlacedDomainEvent()
    {
        // Act
        var result = Order.Place("  Espresso machine ");

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Description.ShouldBe("Espresso machine");
        result.Value.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<OrderPlacedDomainEvent>();
    }

    [Fact]
    public void Place_with_a_too_long_description_fails()
    {
        // Act
        var result = Order.Place(new string('x', Order.MaxDescriptionLength + 1));

        // Assert
        result.Error.ShouldBe(OrderErrors.DescriptionTooLong);
    }

    [Fact]
    public void ChangeDescription_to_the_same_description_fails_without_an_event()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.ClearDomainEvents();

        // Act
        var outcome = order.ChangeDescription("Espresso machine");

        // Assert
        outcome.Error.ShouldBe(new DescriptionUnchanged());
        order.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void MarkShipped_twice_throws_a_domain_exception_with_a_conflict_error()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.MarkShipped(Now);

        // Act
        var exception = Should.Throw<OrderAlreadyShippedException>(() => order.MarkShipped(Now.AddMinutes(1)));

        // Assert
        exception.Error.Type.ShouldBe(ErrorType.Conflict);
        order.ShippedAtUtc.ShouldBe(Now);
    }

    [Fact]
    public void CheckOut_opens_the_checkout_and_raises_OrderCheckedOutDomainEvent()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.ClearDomainEvents();

        // Act
        var result = order.CheckOut("Ada Lovelace");

        // Assert
        result.IsSuccess.ShouldBeTrue();
        order.Checkout.ShouldBe(CheckoutStatus.Open);
        order.DomainEvents.ShouldHaveSingleItem().ShouldBe(new OrderCheckedOutDomainEvent(order.Id, "Ada Lovelace"));
    }

    [Fact]
    public void CheckOut_of_a_shipped_order_fails()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.MarkShipped(Now);

        // Act
        var result = order.CheckOut("Ada Lovelace");

        // Assert
        result.Error.ShouldBe(OrderErrors.AlreadyShipped(order.Id.Value));
    }

    [Fact]
    public void CheckOut_after_a_canceled_checkout_fails()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.CheckOut("Ada Lovelace").IsSuccess.ShouldBeTrue();
        order.CancelCheckout().IsSuccess.ShouldBeTrue();

        // Act
        var result = order.CheckOut("Ada Lovelace");

        // Assert
        result.Error.ShouldBe(OrderErrors.AlreadyCheckedOut(order.Id.Value));
    }

    [Fact]
    public void MarkShipped_during_a_checkout_throws_a_domain_exception_with_a_conflict_error()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.CheckOut("Ada Lovelace").IsSuccess.ShouldBeTrue();

        // Act
        var exception = Should.Throw<OrderInCheckoutException>(() => order.MarkShipped(Now));

        // Assert
        exception.Error.Type.ShouldBe(ErrorType.Conflict);
        order.ShippedAtUtc.ShouldBeNull();
    }

    [Fact]
    public void CompleteCheckout_twice_keeps_the_first_shipping_time()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.CheckOut("Ada Lovelace").IsSuccess.ShouldBeTrue();
        order.CompleteCheckout(Now).IsSuccess.ShouldBeTrue();

        // Act
        var result = order.CompleteCheckout(Now.AddMinutes(1));

        // Assert
        result.IsSuccess.ShouldBeTrue();
        order.Checkout.ShouldBe(CheckoutStatus.Completed);
        order.ShippedAtUtc.ShouldBe(Now);
    }

    [Fact]
    public void CancelCheckout_of_a_completed_checkout_fails()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.CheckOut("Ada Lovelace").IsSuccess.ShouldBeTrue();
        order.CompleteCheckout(Now).IsSuccess.ShouldBeTrue();

        // Act
        var result = order.CancelCheckout();

        // Assert
        result.Error.ShouldBe(OrderErrors.AlreadyShipped(order.Id.Value));
        order.Checkout.ShouldBe(CheckoutStatus.Completed);
    }

    [Fact]
    public void RequestCheckoutCancellation_without_an_open_checkout_fails_without_an_event()
    {
        // Arrange
        var order = Order.Place("Espresso machine").Value;
        order.ClearDomainEvents();

        // Act
        var result = order.RequestCheckoutCancellation();

        // Assert
        result.Error.ShouldBe(OrderErrors.NoOpenCheckout(order.Id.Value));
        order.DomainEvents.ShouldBeEmpty();
    }
}
