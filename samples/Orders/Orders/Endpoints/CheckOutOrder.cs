using Orders.Application.Checkout;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Endpoints;

public static class CheckOutOrder
{
    public sealed record Request(string Recipient);

    /// <summary>
    /// Opens the checkout, which starts <see cref="CheckoutSaga"/>. The order ships later, when it is paid, so a success
    /// answers 202 Accepted.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapPost("orders/{id:guid}/checkout", async (Guid id, Request request, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.SendAsync(new CheckOutOrderCommand(id, request.Recipient), cancellationToken);
                    return result.Match<IResult>(() => TypedResults.Accepted($"/api/orders/{id}"), CustomResults.Problem);
                })
                .WithName("CheckOutOrder")
                .Produces(StatusCodes.Status202Accepted)
                .ProducesErrors(ErrorType.Validation, ErrorType.NotFound, ErrorType.Conflict);
    }
}
