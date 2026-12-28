using Vulthil.Results;

namespace Orders.Domain.Orders;

public static class OrderErrors
{
    public static readonly Error DescriptionRequired =
        Error.Validation("Order.DescriptionRequired", "An order needs a description.");

    public static readonly Error DescriptionTooLong =
        Error.Validation("Order.DescriptionTooLong", $"A description can have at most {Order.MaxDescriptionLength} characters.");

    public static Error AlreadyShipped(Guid id) =>
        Error.Conflict("Order.AlreadyShipped", $"Order {id} has already been shipped.");

    public static Error AlreadyCheckedOut(Guid id) =>
        Error.Conflict("Order.AlreadyCheckedOut", $"Order {id} has already been checked out.");

    public static Error InCheckout(Guid id) =>
        Error.Conflict("Order.InCheckout", $"Order {id} ships when its checkout is paid.");

    public static Error NoOpenCheckout(Guid id) =>
        Error.Conflict("Order.NoOpenCheckout", $"Order {id} has no open checkout.");
}
