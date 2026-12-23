using Vulthil.xUnit;

namespace Vulthil.Results.Tests.Outcomes;

public sealed class OutcomeTests : BaseUnitTestCase
{
    private static readonly ValidationError InvalidDays = new([Error.Validation("Days.Positive", "Days must be positive")]);

    [Fact]
    public void AValueConvertsToASuccessfulOutcome()
    {
        // Arrange
        var shipment = new Shipment(7);

        // Act
        Outcome<Shipment, RescheduleError> outcome = shipment;

        // Assert
        outcome.IsSuccess.ShouldBeTrue();
        outcome.IsFailure.ShouldBeFalse();
        outcome.Value.ShouldBeSameAs(shipment);
        outcome.Error.ShouldBeSameAs(Error.None);
    }

    [Fact]
    public void AnErrorRecordConvertsToAFailedOutcomeWithoutACast()
    {
        // Arrange
        var error = new DeliveryTooSoon(3);

        // Act
        Outcome<Shipment, RescheduleError> outcome = error;

        // Assert
        outcome.IsSuccess.ShouldBeFalse();
        outcome.IsFailure.ShouldBeTrue();
        outcome.Value.ShouldBeSameAs(error);
        outcome.Error.ShouldBeSameAs(error);
    }

    [Fact]
    public void AValidationErrorConvertsToAFailedOutcome()
    {
        // Act
        Outcome<Shipment, RescheduleError> outcome = InvalidDays;

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Value.ShouldBeSameAs(InvalidDays);
        outcome.Error.ShouldBeSameAs(InvalidDays);
    }

    [Fact]
    public void ConvertingNullThrows()
    {
        Should.Throw<ArgumentNullException>(() => { Outcome<Shipment, RescheduleError> _ = (Shipment)null!; });
        Should.Throw<ArgumentNullException>(() => { Outcome<Shipment, RescheduleError> _ = (RescheduleError)null!; });
        Should.Throw<ArgumentNullException>(() => { Outcome<Shipment, RescheduleError> _ = (ValidationError)null!; });
    }

    [Fact]
    public void ADefaultOutcomeIsAFailureWithoutAnError()
    {
        // Arrange
        Outcome<Shipment, RescheduleError> outcome = default;

        // Assert
        outcome.IsSuccess.ShouldBeFalse();
        outcome.IsFailure.ShouldBeTrue();
        outcome.Value.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => outcome.Error).Message.ShouldContain("no case");
        Should.Throw<InvalidOperationException>(() => outcome.Match(_ => "success", _ => "error", _ => "validation"));
    }

    [Fact]
    public void TheErrorOfACaseThatIsNotAnErrorThrows()
    {
        // Arrange
        var outcome = new Outcome<Shipment, string>("too soon");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => outcome.Error);

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        exception.Message.ShouldContain("System.String");
    }

    [Fact]
    public void ErrorNoneIsNotAFailure() =>
        Should.Throw<InvalidOperationException>(() => new Outcome<Shipment, Error>(Error.None).Error);

    [Fact]
    public void AFailureStaysAFailureWhenTheValueTypeCouldAlsoHoldTheError()
    {
        // Act
        var outcome = new Outcome<object, RescheduleError>(new DeliveryTooSoon(3));

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Match(_ => "success", _ => "error", _ => "validation").ShouldBe("error");
    }

    [Fact]
    public void OutcomesWithEqualCasesAreEqual()
    {
        // Arrange
        Outcome<Shipment, RescheduleError> outcome = new DeliveryTooSoon(3);
        Outcome<Shipment, RescheduleError> equal = new DeliveryTooSoon(3);
        Outcome<Shipment, RescheduleError> different = new DeliveryTooSoon(4);

        // Assert
        outcome.ShouldBe(equal);
        outcome.GetHashCode().ShouldBe(equal.GetHashCode());
        outcome.ShouldNotBe(different);
        (outcome == equal).ShouldBeTrue();
        (outcome != different).ShouldBeTrue();
        outcome.Equals((object)equal).ShouldBeTrue();
        outcome.Equals(equal.Value).ShouldBeFalse();
    }

    [Fact]
    public void AResultIsAnOutcomeToo()
    {
        // Arrange
        var error = Error.Conflict("Test", "Test");

        // Act
        IOutcome[] outcomes = [Result.Success(1), Result.Failure(error)];

        // Assert
        outcomes.Select(outcome => outcome.IsSuccess).ShouldBe([true, false]);
        outcomes.Select(outcome => outcome.IsFailure).ShouldBe([false, true]);
        outcomes.Select(outcome => outcome.Error).ShouldBe([Error.None, error]);
    }

#if NET11_0_OR_GREATER
    [Theory]
    [InlineData(0, "validation 1")]
    [InlineData(1, "too soon, minimum 3")]
    [InlineData(13, "not found")]
    [InlineData(5, "arrives in 5")]
    public void ASwitchOnTheOutcomeMatchesEveryCaseWithoutADiscard(int days, string expected)
    {
        // Act
        var description = Reschedule(days) switch
        {
            Shipment shipment => $"arrives in {shipment.Days}",
            DeliveryTooSoon tooSoon => $"too soon, minimum {tooSoon.Minimum}",
            ShipmentNotFound => "not found",
            ValidationError validationError => $"validation {validationError.Errors.Count}",
        };

        // Assert
        description.ShouldBe(expected);
    }

    [Fact]
    public void AUnionOfErrorRecordsIsAFailedOutcomeWithTheErrorOfTheUnion()
    {
        // Arrange
        var error = new PaymentRefused();

        // Act
        Outcome<Shipment, PaymentError> outcome = (PaymentError)error;

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Error.ShouldBeSameAs(error);
        var description = outcome switch
        {
            Shipment => "rescheduled",
            PaymentError paymentError => paymentError switch
            {
                PaymentRefused => "refused",
                CardExpired => "expired",
            },
            ValidationError => "validation",
        };
        description.ShouldBe("refused");
    }

    [Fact]
    public void AnEmptyUnionOfErrorRecordsThrows() =>
        Should.Throw<InvalidOperationException>(() => new Outcome<Shipment, PaymentError>(default(PaymentError)).Error);

    [Fact]
    public void AValueWithAnInterfaceTypeConvertsToASuccessfulOutcome()
    {
        // Arrange
        IReadOnlyList<Shipment> shipments = [new Shipment(1)];

        // Act
        Outcome<IReadOnlyList<Shipment>, RescheduleError> outcome = shipments;

        // Assert
        outcome.Value.ShouldBeSameAs(shipments);
    }

    private static Outcome<Shipment, RescheduleError> Reschedule(int days)
    {
        if (days == 0)
        {
            return InvalidDays;
        }

        if (days == 13)
        {
            return new ShipmentNotFound();
        }

        if (days < 3)
        {
            return new DeliveryTooSoon(3);
        }

        return new Shipment(days);
    }

    [ErrorType(ErrorType.Problem)]
    public sealed record PaymentRefused() : Error("Payment.Refused", "The payment was refused.");

    [ErrorType(ErrorType.Problem)]
    public sealed record CardExpired() : Error("Payment.CardExpired", "The card is expired.");

    private union PaymentError(PaymentRefused, CardExpired);

    public closed record RescheduleError(string Code, string Description) : Error(Code, Description);
#else
    public abstract record RescheduleError(string Code, string Description) : Error(Code, Description);
#endif

    [ErrorType(ErrorType.NotFound)]
    public sealed record ShipmentNotFound() : RescheduleError("Shipment.NotFound", "The shipment does not exist.");

    [ErrorType(ErrorType.Conflict)]
    public sealed record DeliveryTooSoon(int Minimum) : RescheduleError("Shipment.DeliveryTooSoon", $"A delivery needs at least {Minimum} days.");

    public sealed record Shipment(int Days);
}
