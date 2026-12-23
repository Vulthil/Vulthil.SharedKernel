using Microsoft.EntityFrameworkCore;
using Shipments.Domain;
using Shipments.Infrastructure;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Shipments.Application.Shipments;

internal sealed class RescheduleDeliveryCommandHandler(ShipmentsDbContext dbContext)
    : ICommandHandler<RescheduleDeliveryCommand, Outcome<Success, RescheduleDeliveryError>>
{
    public async Task<Outcome<Success, RescheduleDeliveryError>> HandleAsync(RescheduleDeliveryCommand request, CancellationToken cancellationToken = default)
    {
        var id = new ShipmentId(request.ShipmentId);
        var shipment = await dbContext.Shipments.FirstOrDefaultAsync(shipment => shipment.Id == id, cancellationToken);
        if (shipment is null)
        {
            return new ShipmentNotFound(request.ShipmentId);
        }

        var outcome = shipment.RescheduleDelivery(request.EstimatedDeliveryUtc);
        if (outcome.IsSuccess)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return outcome;
    }
}
