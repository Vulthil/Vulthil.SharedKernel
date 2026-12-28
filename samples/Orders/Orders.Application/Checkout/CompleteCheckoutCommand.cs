using Microsoft.EntityFrameworkCore;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Checkout;

/// <summary>
/// The step of <see cref="CheckoutSaga"/> that marks a paid order as shipped. Varig can run a step more than once, and a
/// second run changes nothing.
/// </summary>
public sealed record CompleteCheckoutCommand(Guid OrderId) : ITransactionalCommand<Result>;

public sealed class CompleteCheckoutCommandHandler(IOrdersDbContext dbContext, TimeProvider timeProvider)
    : ICommandHandler<CompleteCheckoutCommand, Result>
{
    public Task<Result> HandleAsync(CompleteCheckoutCommand command, CancellationToken cancellationToken = default)
    {
        var id = new OrderId(command.OrderId);
        return dbContext.Orders
            .FirstOrDefaultAsync(order => order.Id == id, cancellationToken)
            .ToResultAsync(new OrderNotFound(command.OrderId))
            .BindAsync(order => order.CompleteCheckout(timeProvider.GetUtcNow()))
            .TapAsync(() => dbContext.SaveChangesAsync(cancellationToken));
    }
}
