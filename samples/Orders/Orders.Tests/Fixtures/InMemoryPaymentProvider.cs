using System.Collections.Concurrent;
using Orders.Application.Payments;
using Vulthil.Extensions.Testing;

namespace Orders.Tests.Fixtures;

/// <summary>
/// Records the refunds instead of asking for them. As an <see cref="IResettableTestState"/> it is cleared after every
/// test.
/// </summary>
public sealed class InMemoryPaymentProvider : IPaymentProvider, IResettableTestState
{
    private readonly ConcurrentQueue<Refund> _refunds = new();

    public IReadOnlyCollection<Refund> Refunds => _refunds;

    public Task RefundAsync(string paymentId, string idempotencyKey, CancellationToken cancellationToken)
    {
        _refunds.Enqueue(new Refund(paymentId, idempotencyKey));
        return Task.CompletedTask;
    }

    public ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        _refunds.Clear();
        return ValueTask.CompletedTask;
    }

    public sealed record Refund(string PaymentId, string IdempotencyKey);
}
