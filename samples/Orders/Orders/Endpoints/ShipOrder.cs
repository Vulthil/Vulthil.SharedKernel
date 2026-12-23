using Orders.Application.Orders.Ship;
using Orders.Domain.Orders;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Endpoints;

public static class ShipOrder
{
    public sealed record Request(string Recipient);

    /// <summary>
    /// The Shipments service creates the shipment later, so a success answers 202 Accepted. The <c>switch</c> needs no
    /// discard, because the compiler knows every case of the outcome, and <see cref="CustomResults.Problem"/> builds the
    /// same problem response as <c>ToIResult</c> would for the failure. Shipping twice throws a domain exception, which
    /// the problem-details handler answers with a 409. An <see cref="IResult"/> does not document its responses, so the
    /// endpoint lists them.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapPost("orders/{id:guid}/shipments", async (
                    Guid id,
                    Request request,
                    ICommandHandler<ShipOrderCommand, Outcome<Success, OrderNotFound>> handler,
                    CancellationToken cancellationToken) =>
                {
                    var outcome = await handler.HandleAsync(new ShipOrderCommand(id, request.Recipient), cancellationToken);
                    IResult response = outcome switch
                    {
                        Success => TypedResults.Accepted($"/api/orders/{id}"),
                        OrderNotFound error => CustomResults.Problem(error),
                        ValidationError error => CustomResults.Problem(error),
                    };
                    return response;
                })
                .WithName("ShipOrder")
                .Produces(StatusCodes.Status202Accepted)
                .ProducesErrors(ErrorType.Validation, ErrorType.NotFound, ErrorType.Conflict);
    }
}
