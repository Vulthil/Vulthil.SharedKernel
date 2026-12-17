using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig.Tests;

public sealed record OrderPlaced(string OrderId) : IDomainEvent;
