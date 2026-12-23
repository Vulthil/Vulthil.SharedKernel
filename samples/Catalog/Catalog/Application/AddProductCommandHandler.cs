using Catalog.Domain;
using Catalog.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Catalog.Application;

internal sealed class AddProductCommandHandler(CatalogDbContext dbContext, TimeProvider timeProvider)
    : ICommandHandler<AddProductCommand, Outcome<Guid, AddProductError>>
{
    public async Task<Outcome<Guid, AddProductError>> HandleAsync(AddProductCommand request, CancellationToken cancellationToken = default)
    {
        // AnyAsync translates to an EXISTS subquery, which the Linux Cosmos DB emulator does not run.
        var takenBy = await dbContext.Products
            .Where(product => product.Sku == request.Sku)
            .Select(product => product.Sku)
            .FirstOrDefaultAsync(cancellationToken);
        if (takenBy is not null)
        {
            return new SkuTaken(request.Sku);
        }

        return await Product.Create(request.Sku, request.Name, request.Price, timeProvider.GetUtcNow())
            .MapAsync(async product =>
            {
                dbContext.Products.Add(product);
                await dbContext.SaveChangesAsync(cancellationToken);
                return product.Id.Value;
            });
    }
}
