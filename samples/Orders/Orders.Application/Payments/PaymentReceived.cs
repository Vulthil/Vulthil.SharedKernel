namespace Orders.Application.Payments;

/// <summary>
/// Published to the broker when the payment provider reports a payment.
/// </summary>
public sealed record PaymentReceived(string PaymentId, Guid OrderId, decimal Amount);
