using Orders.Application.Payments;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Endpoints;

public static class ReceivePayment
{
    public sealed record Request(string PaymentId, Guid OrderId, decimal Amount);

    /// <summary>
    /// The webhook that the payment provider calls for each payment. The provider does not exist in the samples, so send
    /// the request yourself to pay for an order.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapPost("payments", async (Request request, ISender sender, CancellationToken cancellationToken) =>
                {
                    var result = await sender.SendAsync(
                        new ReceivePaymentCommand(request.PaymentId, request.OrderId, request.Amount),
                        cancellationToken);
                    return result.Match<IResult>(() => TypedResults.Accepted((string?)null), CustomResults.Problem);
                })
                .WithName("ReceivePayment")
                .Produces(StatusCodes.Status202Accepted)
                .ProducesErrors(ErrorType.Validation);
    }
}
