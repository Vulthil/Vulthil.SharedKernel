using FluentValidation;

namespace Orders.Application.Payments;

public sealed class ReceivePaymentCommandValidator : AbstractValidator<ReceivePaymentCommand>
{
    public ReceivePaymentCommandValidator()
    {
        RuleFor(command => command.PaymentId).NotEmpty().MaximumLength(100);
        RuleFor(command => command.OrderId).NotEmpty();
        RuleFor(command => command.Amount).GreaterThan(0);
    }
}
