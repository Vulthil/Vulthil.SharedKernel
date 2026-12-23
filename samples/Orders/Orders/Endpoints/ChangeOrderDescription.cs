using Orders.Application.Orders.ChangeDescription;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Endpoints;

public static class ChangeOrderDescription
{
    public sealed record Request(string Description);

    /// <summary>
    /// An outcome without a value answers 204 No Content on success, and each failure with its problem response. The
    /// endpoint documents the status codes from the errors in the outcome.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapPut("orders/{id:guid}", async (Guid id, Request request, ISender sender, CancellationToken cancellationToken) =>
                {
                    var outcome = await sender.SendAsync(new ChangeOrderDescriptionCommand(id, request.Description), cancellationToken);
                    return outcome.ToIResult();
                })
                .WithName("ChangeOrderDescription");
    }
}
