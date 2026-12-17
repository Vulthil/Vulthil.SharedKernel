using Vulthil.SharedKernel.Events;

namespace Vulthil.Varig.Tests;

public sealed record PaymentReceived(string PaymentId, string OrderId, decimal Amount) : IDomainEvent;
