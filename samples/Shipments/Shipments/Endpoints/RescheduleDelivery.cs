using Shipments.Application.Shipments;
using Shipments.Domain;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Shipments.Endpoints;

/// <summary>
/// Injects the command handler directly instead of <c>ISender</c>; the resolved handler still runs through the
/// pipeline behaviors, so the validator answers an estimate in the past with a 400. <c>ToIResult</c> documents the
/// status codes for OpenAPI from the errors in the outcome, so the endpoint does not list them.
/// </summary>
public sealed class RescheduleDelivery : IEndpoint
{
    public sealed record Request(DateTimeOffset EstimatedDeliveryUtc);

    public void MapEndpoint(IEndpointRouteBuilder app) =>
        app.MapPut("shipments/{id:guid}/estimated-delivery", async (
                Guid id,
                Request request,
                ICommandHandler<RescheduleDeliveryCommand, Outcome<Success, RescheduleDeliveryError>> handler,
                CancellationToken cancellationToken) =>
            {
                var outcome = await handler.HandleAsync(new RescheduleDeliveryCommand(id, request.EstimatedDeliveryUtc), cancellationToken);
                return outcome.ToIResult();
            })
            .WithName("RescheduleDelivery");
}
