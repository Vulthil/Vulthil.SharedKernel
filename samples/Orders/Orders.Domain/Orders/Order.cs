using Orders.Domain.Orders.Events;
using Vulthil.Results;
using Vulthil.SharedKernel.Primitives;

namespace Orders.Domain.Orders;

public sealed class Order : AggregateRoot<OrderId>
{
    public const int MaxDescriptionLength = 100;

    private Order(string description) : base(OrderId.New()) => Description = description;

    public string Description { get; private set; }

    public DateTimeOffset? ShippedAtUtc { get; private set; }

    public CheckoutStatus Checkout { get; private set; }

    public static Result<Order> Place(string description) =>
        ValidateDescription(description)
            .Map(validDescription => new Order(validDescription))
            .Tap(order => order.Raise(new OrderPlacedDomainEvent(order.Id)));

    /// <summary>
    /// <c>Match</c> turns the result of the shared validation into an outcome: every outcome can carry a
    /// <see cref="ValidationError"/>, so <see cref="ChangeDescriptionError"/> does not list the invalid descriptions.
    /// </summary>
    public Outcome<Success, ChangeDescriptionError> ChangeDescription(string description) =>
        ValidateDescription(description).Match<string, Outcome<Success, ChangeDescriptionError>>(
            onSuccess: ApplyDescription,
            onFailure: error => new ValidationError([error]));

    /// <summary>
    /// Records that the order was handed to the Shipments service. Shipping an order twice would send a second
    /// shipment, so a second call breaks an invariant and throws <see cref="OrderAlreadyShippedException"/>; the API
    /// answers it with the problem response of its error. An order in an open checkout ships through the checkout only,
    /// when it is paid.
    /// </summary>
    public void MarkShipped(DateTimeOffset shippedAtUtc)
    {
        if (ShippedAtUtc is not null)
        {
            throw new OrderAlreadyShippedException(Id.Value);
        }

        if (Checkout is CheckoutStatus.Open)
        {
            throw new OrderInCheckoutException(Id.Value);
        }

        ShippedAtUtc = shippedAtUtc;
    }

    public Result CheckOut(string recipient)
    {
        if (ShippedAtUtc is not null)
        {
            return Result.Failure(OrderErrors.AlreadyShipped(Id.Value));
        }

        if (Checkout is not CheckoutStatus.None)
        {
            return Result.Failure(OrderErrors.AlreadyCheckedOut(Id.Value));
        }

        Checkout = CheckoutStatus.Open;
        Raise(new OrderCheckedOutDomainEvent(Id, recipient));
        return Result.Success();
    }

    /// <summary>
    /// Asks the checkout saga to stop. The saga decides: the payment can be complete at the same moment, and then the
    /// order ships. So this changes no state of the order.
    /// </summary>
    public Result RequestCheckoutCancellation()
    {
        if (Checkout is not CheckoutStatus.Open)
        {
            return Result.Failure(OrderErrors.NoOpenCheckout(Id.Value));
        }

        Raise(new CheckoutCancellationRequestedDomainEvent(Id));
        return Result.Success();
    }

    /// <summary>
    /// Ends the checkout of a paid order. The saga can run its step again after a crash, so a completed checkout
    /// succeeds and changes nothing.
    /// </summary>
    public Result CompleteCheckout(DateTimeOffset shippedAtUtc)
    {
        if (Checkout is CheckoutStatus.Completed)
        {
            return Result.Success();
        }

        if (Checkout is not CheckoutStatus.Open)
        {
            return Result.Failure(OrderErrors.NoOpenCheckout(Id.Value));
        }

        Checkout = CheckoutStatus.Completed;
        ShippedAtUtc = shippedAtUtc;
        return Result.Success();
    }

    /// <summary>
    /// Ends the checkout of an order that is not paid in time, or that the customer canceled. An order that was paid but
    /// never checked out gets the status too: its saga has ended, so a checkout that comes later would wait forever.
    /// </summary>
    public Result CancelCheckout()
    {
        if (Checkout is CheckoutStatus.Completed)
        {
            return Result.Failure(OrderErrors.AlreadyShipped(Id.Value));
        }

        Checkout = CheckoutStatus.Canceled;
        return Result.Success();
    }

    private Outcome<Success, ChangeDescriptionError> ApplyDescription(string validDescription)
    {
        if (validDescription == Description)
        {
            return (ChangeDescriptionError)new DescriptionUnchanged();
        }

        Description = validDescription;
        Raise(new OrderDescriptionChangedDomainEvent(Id, Description));
        return new Success();
    }

    private static Result<string> ValidateDescription(string description) =>
        Result.Success(description?.Trim() ?? string.Empty)
            .Ensure(trimmed => trimmed.Length > 0, OrderErrors.DescriptionRequired)
            .Ensure(trimmed => trimmed.Length <= MaxDescriptionLength, OrderErrors.DescriptionTooLong);
}
