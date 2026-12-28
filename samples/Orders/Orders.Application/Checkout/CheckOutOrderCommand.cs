using Microsoft.EntityFrameworkCore;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Checkout;

public sealed record CheckOutOrderCommand(Guid OrderId, string Recipient) : ITransactionalCommand<Result>;

/// <summary>
/// Opens the checkout of an order. The order raises a domain event, and the outbox relay gives the event to
/// <see cref="CheckoutSaga"/> after this command commits.
/// </summary>
public sealed class CheckOutOrderCommandHandler(IOrdersDbContext dbContext) : ICommandHandler<CheckOutOrderCommand, Result>
{
    public Task<Result> HandleAsync(CheckOutOrderCommand command, CancellationToken cancellationToken = default)
    {
        var id = new OrderId(command.OrderId);
        return dbContext.Orders
            .FirstOrDefaultAsync(order => order.Id == id, cancellationToken)
            .ToResultAsync(new OrderNotFound(command.OrderId))
            .BindAsync(order => order.CheckOut(command.Recipient))
            .TapAsync(() => dbContext.SaveChangesAsync(cancellationToken));
    }
}
