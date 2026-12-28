using Microsoft.EntityFrameworkCore;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Checkout;

/// <summary>
/// The step of <see cref="CheckoutSaga"/> that ends a checkout without a shipment. Varig can run a step more than once,
/// and a second run changes nothing.
/// </summary>
public sealed record CancelCheckoutCommand(Guid OrderId) : ITransactionalCommand<Result>;

public sealed class CancelCheckoutCommandHandler(IOrdersDbContext dbContext) : ICommandHandler<CancelCheckoutCommand, Result>
{
    public Task<Result> HandleAsync(CancelCheckoutCommand command, CancellationToken cancellationToken = default)
    {
        var id = new OrderId(command.OrderId);
        return dbContext.Orders
            .FirstOrDefaultAsync(order => order.Id == id, cancellationToken)
            .ToResultAsync(new OrderNotFound(command.OrderId))
            .BindAsync(order => order.CancelCheckout())
            .TapAsync(() => dbContext.SaveChangesAsync(cancellationToken));
    }
}
