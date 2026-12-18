using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class ResultHttpExtensionsTests : BaseUnitTestCase
{
    private static readonly Error FieldIsRequired = Error.Validation("Entity.FieldRequired", "Field is required") with { Field = "Field" };

    public static TheoryData<Error, int> NonValidationErrors => new()
    {
        { Error.NotFound("Entity.NotFound", "Entity was not found"), StatusCodes.Status404NotFound },
        { Error.Conflict("Entity.Conflict", "Entity already exists"), StatusCodes.Status409Conflict },
        { Error.Problem("Entity.Problem", "Entity is in a bad state"), StatusCodes.Status400BadRequest },
        { Error.Failure("Entity.Failure", "Something went wrong"), StatusCodes.Status500InternalServerError },
        { Error.Unauthorized("Entity.Unauthorized", "Caller is not authenticated"), StatusCodes.Status401Unauthorized },
        { Error.Forbidden("Entity.Forbidden", "Caller may not access the entity"), StatusCodes.Status403Forbidden },
    };

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void CustomResultsProblemReturnsProblemHttpResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange

        // Act
        var problemResult = CustomResults.Problem(error);

        // Assert
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        Assert.Equal(error.Description, problemResult.ProblemDetails.Detail);
        Assert.Contains(error.Code, problemResult.ProblemDetails.Extensions.Keys);
    }

    [Fact]
    public void CustomResultsProblemThrowsOnNullError()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => CustomResults.Problem(null!));
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ErrorToIResultReturnsProblemDetailsWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange

        // Act
        var problemResult = error.ToIResult();

        // Assert
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        Assert.Equal(expectedStatusCode, problemResult.ProblemDetails.Status);
        Assert.Equal(error.Description, problemResult.ProblemDetails.Detail);
        Assert.Contains(error.Code, problemResult.ProblemDetails.Extensions.Keys);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ResultToIResultOnFailureReturnsProblemDetailsWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var result = Result.Failure(error);

        // Act
        var httpResult = result.ToIResult();

        // Assert
        var problemResult = Assert.IsType<ProblemHttpResult>(httpResult.Result);
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        Assert.Equal(error.Description, problemResult.ProblemDetails.Detail);
        Assert.Contains(error.Code, problemResult.ProblemDetails.Extensions.Keys);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ResultOfTToIResultOnFailureReturnsProblemDetailsWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var result = Result.Failure<string>(error);

        // Act
        var httpResult = result.ToIResult();

        // Assert
        var problemResult = Assert.IsType<ProblemHttpResult>(httpResult.Result);
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        Assert.Equal(error.Description, problemResult.ProblemDetails.Detail);
        Assert.Contains(error.Code, problemResult.ProblemDetails.Extensions.Keys);
    }

    [Fact]
    public void ResultOfTToIResultOnValidationFailureReturnsValidationProblemWithFieldErrors()
    {
        // Arrange
        var validationError = new ValidationError([FieldIsRequired]);
        var result = Result.Failure<string>(validationError);

        // Act
        var httpResult = result.ToIResult();

        // Assert
        var problemResult = Assert.IsType<ProblemHttpResult>(httpResult.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, problemResult.StatusCode);
        var validationProblem = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Contains("Field", validationProblem.Errors.Keys);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ErrorToActionResultReturnsTheProblemResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();

        // Act
        var actionResult = error.ToActionResult(controller);

        // Assert
        var problem = ProblemOf(actionResult);
        Assert.Equal(expectedStatusCode, problem.StatusCode);
        Assert.Equal(error.Description, problem.ProblemDetails.Detail);
        Assert.Contains(error.Code, problem.ProblemDetails.Extensions.Keys);
    }

    [Fact]
    public void ErrorToActionResultOnValidationErrorReturnsValidationProblemWithFieldErrorsAndDetail()
    {
        // Arrange
        var controller = CreateController();
        var validationError = new ValidationError([FieldIsRequired]);

        // Act
        var actionResult = validationError.ToActionResult(controller);

        // Assert
        var problem = ProblemOf(actionResult);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.StatusCode);
        var problemDetails = Assert.IsType<HttpValidationProblemDetails>(problem.ProblemDetails);
        Assert.Contains("Field", problemDetails.Errors.Keys);
        Assert.Equal(validationError.Description, problemDetails.Detail);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ToIResultAndToActionResultProduceTheSameProblemForTheSameError(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();

        // Act
        var httpResult = error.ToIResult();
        var actionProblem = ProblemOf(error.ToActionResult(controller));

        // Assert
        Assert.Equal(expectedStatusCode, httpResult.StatusCode);
        Assert.Equal(httpResult.StatusCode, actionProblem.StatusCode);
        Assert.Equal(httpResult.ProblemDetails.Detail, actionProblem.ProblemDetails.Detail);
        Assert.Equal(httpResult.ProblemDetails.Extensions.Keys, actionProblem.ProblemDetails.Extensions.Keys);
    }

    [Fact]
    public void ResultToActionResultOnSuccessReturnsNoContent()
    {
        // Arrange
        var controller = CreateController();
        var result = Result.Success();

        // Act
        var actionResult = result.ToActionResult(controller);

        // Assert
        Assert.IsType<NoContentResult>(actionResult);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ResultToActionResultOnFailureReturnsTheProblemResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();
        var result = Result.Failure(error);

        // Act
        var actionResult = result.ToActionResult(controller);

        // Assert
        var problem = ProblemOf(actionResult);
        Assert.Equal(expectedStatusCode, problem.StatusCode);
        Assert.Equal(error.Description, problem.ProblemDetails.Detail);
    }

    [Fact]
    public void ResultOfTToActionResultOnSuccessReturnsOkWithValue()
    {
        // Arrange
        var controller = CreateController();
        var result = Result.Success("value");

        // Act
        var actionResult = result.ToActionResult(controller);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(actionResult);
        Assert.Equal("value", okResult.Value);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ResultOfTToActionResultOnFailureReturnsTheProblemResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();
        var result = Result.Failure<string>(error);

        // Act
        var actionResult = result.ToActionResult(controller);

        // Assert
        Assert.Equal(expectedStatusCode, ProblemOf(actionResult).StatusCode);
    }

    [Fact]
    public void ResultToIResultOnSuccessReturnsNoContent()
    {
        // Arrange
        var result = Result.Success();

        // Act
        var httpResult = result.ToIResult();

        // Assert
        Assert.IsType<NoContent>(httpResult.Result);
    }

    [Fact]
    public void ResultOfTToIResultOnSuccessReturnsOkWithValue()
    {
        // Arrange
        var result = Result.Success("value");

        // Act
        var httpResult = result.ToIResult();

        // Assert
        var ok = Assert.IsType<Ok<string>>(httpResult.Result);
        Assert.Equal("value", ok.Value);
    }

    [Fact]
    public async Task ToActionResultAsyncOnSuccessReturnsNoContent()
    {
        // Arrange
        var controller = CreateController();
        var resultTask = Task.FromResult(Result.Success());

        // Act
        var actionResult = await resultTask.ToActionResultAsync(controller);

        // Assert
        Assert.IsType<NoContentResult>(actionResult);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public async Task ToActionResultAsyncOnFailureReturnsTheProblemResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();
        var resultTask = Task.FromResult(Result.Failure(error));

        // Act
        var actionResult = await resultTask.ToActionResultAsync(controller);

        // Assert
        Assert.Equal(expectedStatusCode, ProblemOf(actionResult).StatusCode);
    }

    [Fact]
    public async Task ToActionResultAsyncThrowsOnNullTask()
    {
        // Arrange
        var controller = CreateController();
        Task<Result> resultTask = null!;

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => resultTask.ToActionResultAsync(controller));
    }

    [Fact]
    public async Task ToActionResultAsyncThrowsOnNullController()
    {
        // Arrange
        var resultTask = Task.FromResult(Result.Success());

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => resultTask.ToActionResultAsync(null!));
    }

    [Fact]
    public async Task ToActionResultAsyncOfTOnSuccessReturnsOkWithValue()
    {
        // Arrange
        var controller = CreateController();
        var resultTask = Task.FromResult(Result.Success("value"));

        // Act
        var actionResult = await resultTask.ToActionResultAsync(controller);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(actionResult);
        Assert.Equal("value", okResult.Value);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public async Task ToActionResultAsyncOfTOnFailureReturnsTheProblemResultWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var controller = CreateController();
        var resultTask = Task.FromResult(Result.Failure<string>(error));

        // Act
        var actionResult = await resultTask.ToActionResultAsync(controller);

        // Assert
        Assert.Equal(expectedStatusCode, ProblemOf(actionResult).StatusCode);
    }

    [Fact]
    public void ToCreatedAtRouteHttpResultOnSuccessReturnsCreatedAtRouteWithRouteNameAndRouteValues()
    {
        // Arrange
        var result = Result.Success("created-value");

        // Act
        var httpResult = result.ToCreatedAtRouteHttpResult("GetThing", value => new { id = value });

        // Assert
        var createdAtRoute = Assert.IsType<CreatedAtRoute<string>>(httpResult.Result);
        Assert.Equal("GetThing", createdAtRoute.RouteName);
        Assert.Equal("created-value", createdAtRoute.Value);
        Assert.Equal(StatusCodes.Status201Created, createdAtRoute.StatusCode);
        Assert.NotNull(createdAtRoute.RouteValues);
    }

    [Fact]
    public void ToCreatedAtRouteHttpResultOnSuccessWithoutRouteNameOrValueFactoryUsesNullRouteNameAndEmptyRouteValues()
    {
        // Arrange
        var result = Result.Success("created-value");

        // Act
        var httpResult = result.ToCreatedAtRouteHttpResult();

        // Assert
        var createdAtRoute = Assert.IsType<CreatedAtRoute<string>>(httpResult.Result);
        Assert.Null(createdAtRoute.RouteName);
        Assert.True(createdAtRoute.RouteValues is null or { Count: 0 });
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void ToCreatedAtRouteHttpResultOnFailureReturnsProblemDetailsWithCodeAndDescription(Error error, int expectedStatusCode)
    {
        // Arrange
        var result = Result.Failure<string>(error);

        // Act
        var httpResult = result.ToCreatedAtRouteHttpResult("GetThing");

        // Assert
        var problemResult = Assert.IsType<ProblemHttpResult>(httpResult.Result);
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        Assert.Equal(error.Description, problemResult.ProblemDetails.Detail);
    }

    [Fact]
    public void ToCreatedAtRouteHttpResultOnValidationFailureReturnsValidationProblemWithFieldErrors()
    {
        // Arrange
        var validationError = new ValidationError([FieldIsRequired]);
        var result = Result.Failure<string>(validationError);

        // Act
        var httpResult = result.ToCreatedAtRouteHttpResult("GetThing");

        // Assert
        var problemResult = Assert.IsType<ProblemHttpResult>(httpResult.Result);
        Assert.Equal(StatusCodes.Status400BadRequest, problemResult.StatusCode);
        var validationProblem = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Contains("Field", validationProblem.Errors.Keys);
    }

    [Fact]
    public void ToCreatedAtRouteHttpResultThrowsOnNullResult()
    {
        // Arrange
        Result<string> result = null!;

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => result.ToCreatedAtRouteHttpResult());
    }

    [Fact]
    public void ErrorToIResultOnValidationErrorReturnsTheSameValidationProblemBodyAsAFailedResult()
    {
        // Arrange
        var validationError = new ValidationError([FieldIsRequired]);

        // Act
        var fromError = validationError.ToIResult();
        var fromResult = Assert.IsType<ProblemHttpResult>(Result.Failure<string>(validationError).ToIResult().Result);

        // Assert
        var errorBody = Assert.IsType<HttpValidationProblemDetails>(fromError.ProblemDetails);
        var resultBody = Assert.IsType<HttpValidationProblemDetails>(fromResult.ProblemDetails);
        Assert.Equal(StatusCodes.Status400BadRequest, fromError.StatusCode);
        Assert.Equal(resultBody.Errors, errorBody.Errors);
        Assert.Equal(resultBody.Detail, errorBody.Detail);
        Assert.Equal(resultBody.Title, errorBody.Title);
    }

    [Fact]
    public void ValidationProblemBodyKeepsTheStandardTitleAndCarriesTheDescriptionAsDetail()
    {
        // Arrange
        var validationError = new ValidationError([FieldIsRequired]);

        // Act
        var problemResult = validationError.ToIResult();

        // Assert
        var body = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Equal("One or more validation errors occurred.", body.Title);
        Assert.Equal(validationError.Description, body.Detail);
        Assert.Equal(["Field is required"], body.Errors["Field"]);
    }

    [Fact]
    public void AValidationProblemListsTheMessagesByFieldAndTheCodesUnderTheSameKeysInTheSameOrder()
    {
        // Arrange
        var validationError = new ValidationError([
            Error.Validation("Email.Required", "Email is required") with { Field = "Email" },
            Error.Validation("Name.Required", "Name is required") with { Field = "Name" },
            Error.Validation("Name.TooShort", "Name is too short") with { Field = "Name" },
        ]);

        // Act
        var problemResult = validationError.ToIResult();

        // Assert
        var body = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Equal(["Email", "Name"], body.Errors.Keys.ToArray());
        Assert.Equal(["Email is required"], body.Errors["Email"]);
        Assert.Equal(["Name is required", "Name is too short"], body.Errors["Name"]);
        var codes = Assert.IsType<Dictionary<string, string[]>>(body.Extensions["errorCodes"]);
        Assert.Equal(["Email", "Name"], codes.Keys.ToArray());
        Assert.Equal(["Email.Required"], codes["Email"]);
        Assert.Equal(["Name.Required", "Name.TooShort"], codes["Name"]);
    }

    [Fact]
    public void ValidationErrorsWithoutAFieldAreListedUnderTheEmptyKey()
    {
        // Arrange
        var validationError = new ValidationError([
            Error.Validation("Order.NoLines", "The order needs at least one line"),
            Error.NotFound("Customer.NotFound", "The customer was not found"),
        ]);

        // Act
        var problemResult = validationError.ToIResult();

        // Assert
        var body = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Equal(["The order needs at least one line", "The customer was not found"], body.Errors[string.Empty]);
        var codes = Assert.IsType<Dictionary<string, string[]>>(body.Extensions["errorCodes"]);
        Assert.Equal(["Order.NoLines", "Customer.NotFound"], codes[string.Empty]);
    }

    [Fact]
    public void ASingleValidationErrorIsListedUnderItsField()
    {
        // Arrange
        var error = Error.Validation("Email.Taken", "Email is already taken") with { Field = "Email" };

        // Act
        var problemResult = error.ToIResult();

        // Assert
        var body = Assert.IsType<HttpValidationProblemDetails>(problemResult.ProblemDetails);
        Assert.Equal(["Email is already taken"], body.Errors["Email"]);
        var codes = Assert.IsType<Dictionary<string, string[]>>(body.Extensions["errorCodes"]);
        Assert.Equal(["Email.Taken"], codes["Email"]);
    }

    [Theory]
    [MemberData(nameof(NonValidationErrors))]
    public void AnyOtherErrorTypeListsItsMessageAndCodeUnderTheEmptyKeyAndKeepsItsCodeMember(Error error, int expectedStatusCode)
    {
        // Act
        var problemResult = error.ToIResult();

        // Assert
        Assert.Equal(expectedStatusCode, problemResult.StatusCode);
        var body = problemResult.ProblemDetails;
        Assert.IsNotType<HttpValidationProblemDetails>(body);
        var messages = Assert.IsType<Dictionary<string, string[]>>(body.Extensions["errors"]);
        Assert.Equal([error.Description], messages[string.Empty]);
        var codes = Assert.IsType<Dictionary<string, string[]>>(body.Extensions["errorCodes"]);
        Assert.Equal([error.Code], codes[string.Empty]);
        Assert.Equal([error.Description], Assert.IsType<string[]>(body.Extensions[error.Code]));
    }

    [Fact]
    public void AnyOtherErrorTypeWithAFieldIsListedUnderItsField()
    {
        // Arrange
        var error = Error.Conflict("Email.Taken", "Email is already in use") with { Field = "Email" };

        // Act
        var problemResult = error.ToIResult();

        // Assert
        var messages = Assert.IsType<Dictionary<string, string[]>>(problemResult.ProblemDetails.Extensions["errors"]);
        Assert.Equal(["Email is already in use"], messages["Email"]);
        var codes = Assert.IsType<Dictionary<string, string[]>>(problemResult.ProblemDetails.Extensions["errorCodes"]);
        Assert.Equal(["Email.Taken"], codes["Email"]);
    }

    [Theory]
    [InlineData("errors")]
    [InlineData("errorCodes")]
    public void ACodeNamedLikeAnErrorMapDoesNotReplaceThatMap(string code)
    {
        // Arrange
        var error = Error.NotFound(code, "The order was not found");

        // Act
        var problemResult = error.ToIResult();

        // Assert
        Assert.IsType<Dictionary<string, string[]>>(problemResult.ProblemDetails.Extensions["errors"]);
        Assert.IsType<Dictionary<string, string[]>>(problemResult.ProblemDetails.Extensions["errorCodes"]);
    }

    public static TheoryData<ErrorType, int, Type> DeclaredErrorMetadata => new()
    {
        { ErrorType.Validation, StatusCodes.Status400BadRequest, typeof(HttpValidationProblemDetails) },
        { ErrorType.Problem, StatusCodes.Status400BadRequest, typeof(ProblemDetails) },
        { ErrorType.NotFound, StatusCodes.Status404NotFound, typeof(ProblemDetails) },
        { ErrorType.Conflict, StatusCodes.Status409Conflict, typeof(ProblemDetails) },
        { ErrorType.Unauthorized, StatusCodes.Status401Unauthorized, typeof(ProblemDetails) },
        { ErrorType.Forbidden, StatusCodes.Status403Forbidden, typeof(ProblemDetails) },
        { ErrorType.Failure, StatusCodes.Status500InternalServerError, typeof(ProblemDetails) },
    };

    [Theory]
    [MemberData(nameof(DeclaredErrorMetadata))]
    public void ProducesErrorAttributeDocumentsTheRuntimeStatusAndProblemSchema(ErrorType errorType, int expectedStatus, Type expectedType)
    {
        // Act
        var attribute = new ProducesErrorAttribute(errorType);

        // Assert
        Assert.Equal(errorType, attribute.ErrorType);
        Assert.Equal(expectedStatus, attribute.StatusCode);
        Assert.Equal(expectedType, attribute.Type);
        var contentTypes = new MediaTypeCollection();
        ((IApiResponseMetadataProvider)attribute).SetContentTypes(contentTypes);
        Assert.Contains("application/problem+json", contentTypes);
    }

    [Fact]
    public void ProducesErrorAttributeDocumentsTheSameStatusTheRuntimeMappingUses()
    {
        // Arrange
        var error = Error.Forbidden("Entity.Forbidden", "Caller may not access the entity");

        // Act
        var attribute = new ProducesErrorAttribute(error.Type);
        var runtime = error.ToIResult();

        // Assert
        Assert.Equal(runtime.StatusCode, attribute.StatusCode);
    }

    [Fact]
    public void ProducesErrorsAddsOneDeclarationPerDistinctErrorType()
    {
        // Arrange
        var builder = new RecordingConventionBuilder();

        // Act
        builder.ProducesErrors(ErrorType.NotFound, ErrorType.Conflict, ErrorType.NotFound);

        // Assert
        var declared = builder.BuildMetadata().OfType<ProducesErrorAttribute>().Select(attribute => attribute.ErrorType).ToArray();
        Assert.Equal(new[] { ErrorType.NotFound, ErrorType.Conflict }, declared);
    }

    [Fact]
    public void ProducesErrorsReturnsTheSameBuilderForChaining()
    {
        // Arrange
        var builder = new RecordingConventionBuilder();

        // Act
        var returned = builder.ProducesErrors(ErrorType.NotFound);

        // Assert
        Assert.Same(builder, returned);
    }

    [Fact]
    public void ProducesErrorsThrowsOnNullBuilder()
    {
        // Arrange
        RecordingConventionBuilder builder = null!;

        // Act
        var act = () => builder.ProducesErrors(ErrorType.NotFound);

        // Assert
        Assert.Throws<ArgumentNullException>(act);
    }

    private sealed class RecordingConventionBuilder : IEndpointConventionBuilder
    {
        private readonly List<Action<EndpointBuilder>> _conventions = [];

        public void Add(Action<EndpointBuilder> convention) => _conventions.Add(convention);

        public IReadOnlyList<object> BuildMetadata()
        {
            var endpointBuilder = new RouteEndpointBuilder(requestDelegate: null, RoutePatternFactory.Parse("/"), order: 0);
            foreach (var convention in _conventions)
            {
                convention(endpointBuilder);
            }

            return [.. endpointBuilder.Metadata];
        }
    }

    private static ProblemHttpResult ProblemOf(IActionResult actionResult)
        => Assert.IsType<ProblemHttpActionResult>(actionResult).Problem;

    private static TestController CreateController()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        var provider = services.BuildServiceProvider();

        return new TestController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = provider }
            }
        };
    }

    private sealed class TestController : ControllerBase;
}
