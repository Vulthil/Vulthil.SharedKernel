using Vulthil.SharedKernel.Events;

namespace Orders.Domain.Orders.Events;

public sealed record CheckoutCancellationRequestedDomainEvent(OrderId OrderId) : IDomainEvent;
