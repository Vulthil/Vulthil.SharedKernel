using FluentValidation;

namespace Orders.Application.Checkout;

public sealed class CheckOutOrderCommandValidator : AbstractValidator<CheckOutOrderCommand>
{
    public CheckOutOrderCommandValidator() => RuleFor(command => command.Recipient).NotEmpty().MaximumLength(200);
}
