using Vulthil.SharedKernel.Exceptions;

namespace Orders.Domain.Orders;

public sealed class OrderInCheckoutException(Guid orderId) : DomainException(OrderErrors.InCheckout(orderId));
