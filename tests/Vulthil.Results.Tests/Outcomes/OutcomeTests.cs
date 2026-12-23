using Vulthil.xUnit;

namespace Vulthil.Results.Tests.Outcomes;

public sealed class OutcomeTests : BaseUnitTestCase
{
    private static readonly ValidationError InvalidNights = new([Error.Validation("Nights.Positive", "Nights must be positive")]);

    [Fact]
    public void AValueConvertsToASuccessfulOutcome()
    {
        // Arrange
        var booking = new Booking(7);

        // Act
        Outcome<Booking, BookingError> outcome = booking;

        // Assert
        outcome.IsSuccess.ShouldBeTrue();
        outcome.IsFailure.ShouldBeFalse();
        outcome.Value.ShouldBeSameAs(booking);
        outcome.Error.ShouldBeSameAs(Error.None);
    }

    [Fact]
    public void AnErrorRecordConvertsToAFailedOutcomeWithoutACast()
    {
        // Arrange
        var error = new StayTooShort(3);

        // Act
        Outcome<Booking, BookingError> outcome = error;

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
        Outcome<Booking, BookingError> outcome = InvalidNights;

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Value.ShouldBeSameAs(InvalidNights);
        outcome.Error.ShouldBeSameAs(InvalidNights);
    }

    [Fact]
    public void ANullCaseThrows()
    {
        Should.Throw<ArgumentNullException>(() => new Outcome<Booking, BookingError>((Booking)null!));
        Should.Throw<ArgumentNullException>(() => new Outcome<Booking, BookingError>((BookingError)null!));
        Should.Throw<ArgumentNullException>(() => new Outcome<Booking, BookingError>((ValidationError)null!));
    }

    [Fact]
    public void AnErrorCaseThatIsNotAnErrorThrows()
    {
        // Act
        var exception = Should.Throw<ArgumentException>(() => new Outcome<Booking, string>("too short"));

        // Assert
        exception.Message.ShouldContain("System.String");
    }

    [Fact]
    public void ErrorNoneIsNotAFailure() =>
        Should.Throw<ArgumentException>(() => new Outcome<Booking, Error>(Error.None));

    [Fact]
    public void AFailureStaysAFailureWhenTheValueTypeCouldAlsoHoldTheError()
    {
        // Act
        var outcome = new Outcome<object, BookingError>(new StayTooShort(3));

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Match(_ => "success", _ => "error", _ => "validation").ShouldBe("error");
    }

    [Fact]
    public void OutcomesWithEqualCasesAreEqual()
    {
        // Arrange
        Outcome<Booking, BookingError> outcome = new StayTooShort(3);
        Outcome<Booking, BookingError> equal = new StayTooShort(3);
        Outcome<Booking, BookingError> different = new StayTooShort(4);

        // Assert
        outcome.ShouldBe(equal);
        outcome.GetHashCode().ShouldBe(equal.GetHashCode());
        outcome.ShouldNotBe(different);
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
    [InlineData(1, "too short, minimum 3")]
    [InlineData(13, "not found")]
    [InlineData(5, "booked 5")]
    public void ASwitchOnTheOutcomeMatchesEveryCaseWithoutADiscard(int nights, string expected)
    {
        // Act
        var description = Book(nights) switch
        {
            Booking booking => $"booked {booking.Nights}",
            StayTooShort tooShort => $"too short, minimum {tooShort.Minimum}",
            ApartmentNotFound => "not found",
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
        Outcome<Booking, PaymentError> outcome = (PaymentError)error;

        // Assert
        outcome.IsFailure.ShouldBeTrue();
        outcome.Error.ShouldBeSameAs(error);
        var description = outcome switch
        {
            Booking => "booked",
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
        Should.Throw<ArgumentException>(() => new Outcome<Booking, PaymentError>(default(PaymentError)));

    [Fact]
    public void AValueWithAnInterfaceTypeConvertsToASuccessfulOutcome()
    {
        // Arrange
        IReadOnlyList<Booking> bookings = [new Booking(1)];

        // Act
        Outcome<IReadOnlyList<Booking>, BookingError> outcome = bookings;

        // Assert
        outcome.Value.ShouldBeSameAs(bookings);
    }

    private static Outcome<Booking, BookingError> Book(int nights)
    {
        if (nights == 0)
        {
            return InvalidNights;
        }

        if (nights == 13)
        {
            return new ApartmentNotFound();
        }

        if (nights < 3)
        {
            return new StayTooShort(3);
        }

        return new Booking(nights);
    }

    [ErrorType(ErrorType.Problem)]
    public sealed record PaymentRefused() : Error("Payment.Refused", "The payment was refused.");

    [ErrorType(ErrorType.Problem)]
    public sealed record CardExpired() : Error("Payment.CardExpired", "The card is expired.");

    private union PaymentError(PaymentRefused, CardExpired);

    public closed record BookingError(string Code, string Description) : Error(Code, Description);
#else
    public abstract record BookingError(string Code, string Description) : Error(Code, Description);
#endif

    [ErrorType(ErrorType.NotFound)]
    public sealed record ApartmentNotFound() : BookingError("Apartment.NotFound", "The apartment does not exist.");

    [ErrorType(ErrorType.Conflict)]
    public sealed record StayTooShort(int Minimum) : BookingError("Booking.StayTooShort", $"The minimum stay is {Minimum} nights.");

    public sealed record Booking(int Nights);
}
