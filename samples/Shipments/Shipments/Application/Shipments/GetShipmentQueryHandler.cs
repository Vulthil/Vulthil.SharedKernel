using Microsoft.EntityFrameworkCore;
using Shipments.Domain;
using Shipments.Infrastructure;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Shipments.Application.Shipments;

internal sealed class GetShipmentQueryHandler(ShipmentsDbContext dbContext)
    : IQueryHandler<GetShipmentQuery, Outcome<ShipmentDto, ShipmentNotFound>>
{
    public async Task<Outcome<ShipmentDto, ShipmentNotFound>> HandleAsync(GetShipmentQuery request, CancellationToken cancellationToken = default)
    {
        var id = new ShipmentId(request.Id);
        var shipment = await dbContext.Shipments
            .AsNoTracking()
            .Include(shipment => shipment.TrackingEvents)
            .FirstOrDefaultAsync(shipment => shipment.Id == id, cancellationToken);
        if (shipment is null)
        {
            return new ShipmentNotFound(request.Id);
        }

        return ShipmentDto.FromModel(shipment);
    }
}
