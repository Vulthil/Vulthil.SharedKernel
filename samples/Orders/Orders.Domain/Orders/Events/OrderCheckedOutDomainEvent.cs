using Vulthil.SharedKernel.Events;

namespace Orders.Domain.Orders.Events;

public sealed record OrderCheckedOutDomainEvent(OrderId OrderId, string Recipient) : IDomainEvent;
