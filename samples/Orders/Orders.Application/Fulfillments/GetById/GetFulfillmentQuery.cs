using Microsoft.EntityFrameworkCore;
using Orders.Domain.Fulfillments;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Fulfillments.GetById;

public sealed record GetFulfillmentQuery(Guid Id) : IQuery<Outcome<FulfillmentDto, FulfillmentNotFound>>;

internal sealed class GetFulfillmentQueryHandler(IOrdersDbContext dbContext)
    : IQueryHandler<GetFulfillmentQuery, Outcome<FulfillmentDto, FulfillmentNotFound>>
{
    public async Task<Outcome<FulfillmentDto, FulfillmentNotFound>> HandleAsync(GetFulfillmentQuery request, CancellationToken cancellationToken = default)
    {
        var id = new FulfillmentId(request.Id);
        var fulfillment = await dbContext.Fulfillments
            .AsNoTracking()
            .FirstOrDefaultAsync(fulfillment => fulfillment.Id == id, cancellationToken);
        if (fulfillment is null)
        {
            return new FulfillmentNotFound(request.Id);
        }

        return FulfillmentDto.FromModel(fulfillment);
    }
}
