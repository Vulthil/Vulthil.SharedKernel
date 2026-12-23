using Vulthil.xUnit;

namespace Vulthil.Results.Tests.Errors;

public sealed class ErrorTypeAttributeTests : BaseUnitTestCase
{
    [Fact]
    public void ADerivedErrorTakesItsTypeFromTheAttribute() =>
        new UserMissing(4).Type.ShouldBe(ErrorType.NotFound);

    [Fact]
    public void ADerivedErrorWithoutAnAttributeTakesTheOneOfItsBaseRecord() =>
        new UserArchived().Type.ShouldBe(ErrorType.Conflict);

    [Fact]
    public void ADerivedErrorWithoutAnyAttributeThrowsWithItsName()
    {
        // Act
        var exception = Should.Throw<InvalidOperationException>(() => new Undeclared());

        // Assert
        exception.Message.ShouldContain(nameof(Undeclared));
    }

    [Fact]
    public void TheValidationErrorDeclaresTheTypeItHas() =>
        typeof(ValidationError).GetCustomAttributes(typeof(ErrorTypeAttribute), inherit: true)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<ErrorTypeAttribute>()
            .ErrorType.ShouldBe(new ValidationError([Error.NullValue]).Type);

    [ErrorType(ErrorType.NotFound)]
    public sealed record UserMissing(int Id) : Error("User.Missing", $"User {Id} does not exist.");

    [ErrorType(ErrorType.Conflict)]
    public abstract record UserConflict(string Code, string Description) : Error(Code, Description);

    public sealed record UserArchived() : UserConflict("User.Archived", "The user is archived.");

    public sealed record Undeclared() : Error("Undeclared", "Undeclared");
}
