using Orders.Application.Checkout;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Endpoints;

public static class CancelCheckout
{
    /// <summary>
    /// A success answers 202 Accepted, because <see cref="CheckoutSaga"/> decides: the checkout status of the order shows
    /// whether the cancellation or the payment came first.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapDelete("orders/{id:guid}/checkout", async (Guid id, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.SendAsync(new RequestCheckoutCancellationCommand(id), cancellationToken);
                    return result.Match<IResult>(() => TypedResults.Accepted($"/api/orders/{id}"), CustomResults.Problem);
                })
                .WithName("CancelCheckout")
                .Produces(StatusCodes.Status202Accepted)
                .ProducesErrors(ErrorType.NotFound, ErrorType.Conflict);
    }
}
