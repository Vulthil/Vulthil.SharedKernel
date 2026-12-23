using Catalog.Domain;
using Catalog.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Catalog.Application;

internal sealed class GetProductQueryHandler(CatalogDbContext dbContext)
    : IQueryHandler<GetProductQuery, Outcome<ProductDto, ProductNotFound>>
{
    public async Task<Outcome<ProductDto, ProductNotFound>> HandleAsync(GetProductQuery request, CancellationToken cancellationToken = default)
    {
        var id = new ProductId(request.Id);
        var product = await dbContext.Products
            .AsNoTracking()
            .FirstOrDefaultAsync(product => product.Id == id, cancellationToken);
        if (product is null)
        {
            return new ProductNotFound(request.Id);
        }

        return ProductDto.FromModel(product);
    }
}
