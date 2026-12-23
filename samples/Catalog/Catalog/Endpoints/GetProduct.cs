using Catalog.Application;
using Catalog.Domain;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.SharedKernel.Application.Messaging;

namespace Catalog.Endpoints;

public sealed class GetProduct : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app) =>
        app.MapGet("products/{id:guid}", async (Guid id, IQueryHandler<GetProductQuery, Outcome<ProductDto, ProductNotFound>> handler, CancellationToken cancellationToken) =>
            {
                var outcome = await handler.HandleAsync(new GetProductQuery(id), cancellationToken);
                return outcome.ToIResult();
            })
            .WithName("GetProduct")
            .WithTags("Products");
}
