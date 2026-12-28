using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Orders.Domain.Orders;

namespace Orders.Infrastructure.Data.EntityConfigurations;

public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.HasKey(order => order.Id);
        builder.Property(order => order.Id)
            .HasConversion(id => id.Value, value => new OrderId(value))
            .ValueGeneratedNever();

        builder.Property(order => order.Description).HasMaxLength(Order.MaxDescriptionLength).IsRequired();
        builder.Property(order => order.Checkout).HasConversion<string>().HasMaxLength(20);

        // A manual shipment and a checkout can change the order at the same moment, and then only one of them may ship it.
        // Npgsql maps a row version to the system column xmin, so the table gets no extra column.
        builder.Property<uint>("Version").IsRowVersion();
    }
}
