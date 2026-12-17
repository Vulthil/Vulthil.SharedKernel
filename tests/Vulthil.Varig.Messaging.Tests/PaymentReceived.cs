namespace Vulthil.Varig.Messaging.Tests;

public sealed record PaymentReceived(string? OrderId, decimal Amount);
