using Microsoft.EntityFrameworkCore;
using Orders.Domain.Fulfillments;
using Orders.Domain.Orders;

namespace Orders.Application;

public interface IOrdersDbContext
{
    DbSet<Order> Orders { get; }

    DbSet<Fulfillment> Fulfillments { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
