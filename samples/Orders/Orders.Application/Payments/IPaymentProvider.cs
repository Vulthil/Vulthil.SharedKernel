namespace Orders.Application.Payments;

/// <summary>
/// The company that takes the payments. It ignores a second refund with the same idempotency key.
/// </summary>
public interface IPaymentProvider
{
    Task RefundAsync(string paymentId, string idempotencyKey, CancellationToken cancellationToken);
}
