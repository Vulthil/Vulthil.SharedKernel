using Microsoft.Extensions.Logging;
using Orders.Application.Payments;

namespace Orders.Infrastructure.Payments;

/// <summary>
/// Plays the payment provider, which does not exist in the samples.
/// </summary>
internal sealed class LoggingPaymentProvider(ILogger<LoggingPaymentProvider> logger) : IPaymentProvider
{
    public Task RefundAsync(string paymentId, string idempotencyKey, CancellationToken cancellationToken)
    {
        logger.LogInformation("Refunding payment {PaymentId} with idempotency key {IdempotencyKey}", paymentId, idempotencyKey);
        return Task.CompletedTask;
    }
}
