using Microsoft.EntityFrameworkCore;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Checkout;

/// <summary>
/// Asks <see cref="CheckoutSaga"/> to stop, for the customer. The saga ends the checkout with
/// <see cref="CancelCheckoutCommand"/>.
/// </summary>
public sealed record RequestCheckoutCancellationCommand(Guid OrderId) : ITransactionalCommand<Result>;

public sealed class RequestCheckoutCancellationCommandHandler(IOrdersDbContext dbContext)
    : ICommandHandler<RequestCheckoutCancellationCommand, Result>
{
    public Task<Result> HandleAsync(RequestCheckoutCancellationCommand command, CancellationToken cancellationToken = default)
    {
        var id = new OrderId(command.OrderId);
        return dbContext.Orders
            .FirstOrDefaultAsync(order => order.Id == id, cancellationToken)
            .ToResultAsync(new OrderNotFound(command.OrderId))
            .BindAsync(order => order.RequestCheckoutCancellation())
            .TapAsync(() => dbContext.SaveChangesAsync(cancellationToken));
    }
}
