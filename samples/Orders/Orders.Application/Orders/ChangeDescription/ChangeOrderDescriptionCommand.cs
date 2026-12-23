using Microsoft.EntityFrameworkCore;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Orders.ChangeDescription;

public sealed record ChangeOrderDescriptionCommand(Guid OrderId, string Description)
    : ITransactionalCommand<Outcome<Success, ChangeDescriptionError>>;

/// <summary>
/// The transactional behavior commits a successful outcome and rolls a failed one back, as it does for a result.
/// </summary>
public sealed class ChangeOrderDescriptionCommandHandler(IOrdersDbContext dbContext)
    : ICommandHandler<ChangeOrderDescriptionCommand, Outcome<Success, ChangeDescriptionError>>
{
    public async Task<Outcome<Success, ChangeDescriptionError>> HandleAsync(ChangeOrderDescriptionCommand command, CancellationToken cancellationToken = default)
    {
        var id = new OrderId(command.OrderId);
        var order = await dbContext.Orders.FirstOrDefaultAsync(order => order.Id == id, cancellationToken);
        if (order is null)
        {
            return (ChangeDescriptionError)new OrderNotFound(command.OrderId);
        }

        var outcome = order.ChangeDescription(command.Description);
        if (outcome.IsSuccess)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return outcome;
    }
}
