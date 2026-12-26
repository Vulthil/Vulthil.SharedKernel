using System.Net;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Http.Tests;

/// <summary>
/// Pins what comes back when the answer is not a problem response of <c>Vulthil.SharedKernel.Api</c>: the answer of a
/// proxy, of ASP.NET Core itself, or of another service.
/// </summary>
public sealed class ForeignProblemTests : BaseUnitTestCase
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html><body>Bad gateway at internal-host</body></html>")]
    [InlineData("\"text\"")]
    [InlineData("[1]")]
    [InlineData("null")]
    public void ABodyThatIsNotAProblemGivesTheStatusCode(string? body)
    {
        // Act
        var error = HttpErrors.FromResponse(HttpStatusCode.BadGateway, body);

        // Assert
        error.ShouldBe(Error.Failure("Http.502", "The service answered with the status code 502."));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, ErrorType.Problem)]
    [InlineData(HttpStatusCode.UnprocessableContent, ErrorType.Problem)]
    [InlineData(HttpStatusCode.Unauthorized, ErrorType.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, ErrorType.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, ErrorType.NotFound)]
    [InlineData(HttpStatusCode.Conflict, ErrorType.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests, ErrorType.Failure)]
    [InlineData(HttpStatusCode.Redirect, ErrorType.Failure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ErrorType.Failure)]
    public void TheStatusCodeGivesTheTypeWhenTheBodyHasNoError(HttpStatusCode statusCode, ErrorType expected)
    {
        // Act
        var error = HttpErrors.FromResponse(statusCode, body: null);

        // Assert
        error.Type.ShouldBe(expected);
    }

    [Fact]
    public void AProblemWithoutErrorsGivesItsDetail()
    {
        // Act
        var error = HttpErrors.FromResponse(HttpStatusCode.TooManyRequests, """{"title":"Slow down","detail":"Wait 10 seconds."}""");

        // Assert
        error.ShouldBe(Error.Failure("Http.429", "Wait 10 seconds."));
    }

    [Fact]
    public void AProblemWithoutADetailGivesItsTitle()
    {
        // Act
        var error = HttpErrors.FromResponse(HttpStatusCode.Unauthorized, """{"title":"Unauthorized","detail":null}""");

        // Assert
        error.ShouldBe(Error.Unauthorized("Http.401", "Unauthorized"));
    }

    [Fact]
    public void TheValidationProblemOfAspNetCoreGivesItsMessagesWithTheStatusCodeAsTheCode()
    {
        // Act
        var error = HttpErrors.FromResponse(
            HttpStatusCode.BadRequest,
            """{"title":"One or more validation errors occurred.","errors":{"Name":["The Name field is required."],"Age":["Too low.","Not even."]}}""");

        // Assert
        error.ShouldBe(new ValidationError([
            Error.Validation("Http.400", "The Name field is required.") with { Field = "Name" },
            Error.Validation("Http.400", "Too low.") with { Field = "Age" },
            Error.Validation("Http.400", "Not even.") with { Field = "Age" },
        ]));
    }

    [Theory]
    [InlineData("""{"errors":"text"}""")]
    [InlineData("""{"errors":{"Name":"text"}}""")]
    [InlineData("""{"errors":{"Name":[1,null,{}]}}""")]
    [InlineData("""{"errors":{},"errorCodes":{}}""")]
    [InlineData("""{"errors":[{"message":"text"}]}""")]
    public void ErrorsInAnotherShapeAreIgnored(string body)
    {
        // Act
        var error = HttpErrors.FromResponse(HttpStatusCode.BadRequest, body);

        // Assert
        error.ShouldBe(Error.Problem("Http.400", "The service answered with the status code 400."));
    }

    [Fact]
    public void AMessageWithoutACodeGetsTheStatusCodeAsItsCode()
    {
        // Act
        var error = HttpErrors.FromResponse(HttpStatusCode.Conflict, """{"errors":{"":["Taken."]},"errorCodes":{"Other":["Other.Code"]}}""");

        // Assert
        error.ShouldBe(Error.Conflict("Http.409", "Taken."));
    }

    [Fact]
    public void AProblemErrorWithItsOwnStatusCodeIsAProblem()
    {
        // Act
        var error = HttpErrors.FromResponse(
            HttpStatusCode.UnprocessableContent,
            """{"detail":"The show is over.","errors":{"":["The show is over."]},"errorCodes":{"":["Ticket.Over"]}}""");

        // Assert
        error.ShouldBe(Error.Problem("Ticket.Over", "The show is over."));
    }
}
