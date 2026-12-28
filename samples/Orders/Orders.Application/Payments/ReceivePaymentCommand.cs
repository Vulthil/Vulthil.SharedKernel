using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Orders.Application.Payments;

public sealed record ReceivePaymentCommand(string PaymentId, Guid OrderId, decimal Amount) : ITransactionalCommand<Result>;

/// <summary>
/// Publishes the payment. The command is transactional, so the outbox stores the event before the payment provider gets
/// its answer, and a broker that is down loses no payment. The provider can report a payment twice, so the payment id is
/// the message id: Varig keeps one event for each message id.
/// </summary>
public sealed class ReceivePaymentCommandHandler(IPublisher publisher) : ICommandHandler<ReceivePaymentCommand, Result>
{
    public async Task<Result> HandleAsync(ReceivePaymentCommand command, CancellationToken cancellationToken = default)
    {
        await publisher.PublishAsync(
            new PaymentReceived(command.PaymentId, command.OrderId, command.Amount),
            context =>
            {
                context.SetMessageId(command.PaymentId);
                return ValueTask.CompletedTask;
            },
            cancellationToken);
        return Result.Success();
    }
}
