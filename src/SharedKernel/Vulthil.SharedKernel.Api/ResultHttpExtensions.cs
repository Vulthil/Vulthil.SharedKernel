using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Provides extension methods for converting <see cref="Result"/> values to HTTP responses.
/// </summary>
public static class ResultHttpExtensions
{
    /// <summary>
    /// Converts a <see cref="Task{Result}"/> to an <see cref="IActionResult"/>, returning 204 No Content on success.
    /// </summary>
    public static async Task<IActionResult> ToActionResultAsync(this Task<Result> resultTask, ControllerBase controller)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(controller);

        return (await resultTask.ConfigureAwait(false)).ToActionResult(controller);
    }

    /// <summary>
    /// Converts a <see cref="Task{Result}"/> to an <see cref="IActionResult"/>, returning 200 OK with the value on success.
    /// </summary>
    public static async Task<IActionResult> ToActionResultAsync<T>(this Task<Result<T>> resultTask, ControllerBase controller)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(controller);

        return (await resultTask.ConfigureAwait(false)).ToActionResult(controller);
    }

    /// <summary>
    /// Converts an <see cref="Error"/> to an <see cref="IActionResult"/> that writes the same RFC 7807 problem response as
    /// the minimal-API path (see <see cref="CustomResults.Problem"/>), so a controller and a minimal API endpoint answer
    /// the same error with the same status and body.
    /// </summary>
    public static IActionResult ToActionResult(this Error error, ControllerBase controller)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(controller);

        return new ProblemHttpActionResult(CustomResults.Problem(error));
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an <see cref="IActionResult"/>, returning 200 OK with the value on success.
    /// </summary>
    public static IActionResult ToActionResult<T>(this Result<T> result, ControllerBase controller)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(controller);

        if (result.IsSuccess)
        {
            return controller.Ok(result.Value);
        }

        return result.Error.ToActionResult(controller);
    }


    /// <summary>
    /// Converts a <see cref="Result"/> to an <see cref="IActionResult"/>, returning 204 No Content on success.
    /// </summary>
    public static IActionResult ToActionResult(this Result result, ControllerBase controller)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(controller);

        if (result.IsSuccess)
        {
            return controller.NoContent();
        }

        return result.Error.ToActionResult(controller);
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to a typed <see cref="IResult"/>: <c>201 Created</c> with the value and a
    /// <c>Location</c> for the named route on success, otherwise the problem response for the error (see
    /// <see cref="CustomResults.Problem"/>). The success member documents itself for OpenAPI; declare the error types the
    /// endpoint can produce with <see cref="ProducesErrorsExtensions.ProducesErrors{TBuilder}"/> or
    /// <see cref="ProducesErrorAttribute"/> so exactly those problem responses are documented.
    /// </summary>
    public static Results<CreatedAtRoute<T>, ProblemHttpResult> ToCreatedAtRouteHttpResult<T>(this Result<T> result, string? routeName = null, Func<T, object?>? routeValueFactory = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess)
        {
            return TypedResults.CreatedAtRoute(result.Value, routeName, routeValueFactory != null ? routeValueFactory(result.Value) : null);
        }

        return CustomResults.Problem(result.Error);
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to a typed <see cref="IResult"/>: <c>200 OK</c> with the value on success,
    /// otherwise the problem response for the error (see <see cref="CustomResults.Problem"/>). The success member
    /// documents itself for OpenAPI; declare the error types the endpoint can produce with
    /// <see cref="ProducesErrorsExtensions.ProducesErrors{TBuilder}"/> or <see cref="ProducesErrorAttribute"/> so exactly
    /// those problem responses are documented.
    /// </summary>
    public static Results<Ok<T>, ProblemHttpResult> ToIResult<T>(this Result<T> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess)
        {
            return TypedResults.Ok(result.Value);
        }

        return CustomResults.Problem(result.Error);
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to a typed <see cref="IResult"/>: <c>204 No Content</c> on success, otherwise the
    /// problem response for the error (see <see cref="CustomResults.Problem"/>). The success member documents itself for
    /// OpenAPI; declare the error types the endpoint can produce with
    /// <see cref="ProducesErrorsExtensions.ProducesErrors{TBuilder}"/> or <see cref="ProducesErrorAttribute"/> so exactly
    /// those problem responses are documented.
    /// </summary>
    public static Results<NoContent, ProblemHttpResult> ToIResult(this Result result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess)
        {
            return TypedResults.NoContent();
        }

        return CustomResults.Problem(result.Error);
    }

    /// <summary>
    /// Converts an <see cref="Error"/> to the same <see cref="ProblemHttpResult"/> problem response a failed result
    /// produces (see <see cref="CustomResults.Problem"/>).
    /// </summary>
    public static ProblemHttpResult ToIResult(this Error error) => CustomResults.Problem(error);
}

/// <summary>
/// Provides factory methods for creating problem-detail HTTP responses from <see cref="Error"/> values.
/// </summary>
public static class CustomResults
{
    /// <summary>
    /// Creates the RFC 7807 problem response for an <see cref="Error"/>, with the status code mapped from its
    /// <see cref="ErrorType"/> and the description as <c>detail</c>. Every problem body has an <c>errors</c> map that
    /// lists the error messages by <see cref="Error.Field"/>, and an <c>errorCodes</c> member that lists their codes
    /// under the same keys, in the same order; an error without a field is listed under the empty key. A
    /// <see cref="ErrorType.Validation"/> error produces the standard <see cref="HttpValidationProblemDetails"/> body,
    /// with one entry per inner error. Every other error type produces a <see cref="ProblemDetails"/> body with the one
    /// error in both maps, and also carries the error code as a member that holds the description. An error record with a
    /// <see cref="PublicErrorAttribute"/> adds an <c>errorData</c> member with its name and its own properties. Every failure path
    /// of the typed-result and action-result extensions goes through this method, so a failed result and a bare error
    /// yield the same response on the minimal-API and the MVC path.
    /// </summary>
    /// <param name="error">The error to convert.</param>
    /// <returns>A <see cref="ProblemHttpResult"/> representing the problem response.</returns>
    public static ProblemHttpResult Problem(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return TypedResults.Problem(CreateProblemDetails(error));
    }

    /// <summary>
    /// Builds the problem body for an <see cref="Error"/> (see <see cref="Problem"/>). Every problem response for an
    /// error starts from this body — a failed result, a bare error, and an exception that carries an error — and the
    /// problem-details service completes it with the type, title, instance and trace identifiers.
    /// </summary>
    /// <param name="error">The error to convert.</param>
    /// <returns>The problem body, with its <see cref="ProblemDetails.Status"/> set.</returns>
    internal static ProblemDetails CreateProblemDetails(Error error)
    {
        var statusCode = GetStatusCode(error.Type);
        IReadOnlyList<Error> fieldErrors = error is ValidationError validationError ? validationError.Errors : [error];
        var messages = GroupByField(fieldErrors, static fieldError => fieldError.Description);
        var codes = GroupByField(fieldErrors, static fieldError => fieldError.Code);

        if (error.Type == ErrorType.Validation)
        {
            var validationProblem = new HttpValidationProblemDetails(messages)
            {
                Detail = error.Description,
                Status = statusCode,
            };
            validationProblem.Extensions[ProblemMembers.ErrorCodes] = codes;
            AddErrorData(validationProblem, error);

            return validationProblem;
        }

        var problemDetails = new ProblemDetails
        {
            Detail = error.Description,
            Status = statusCode,
        };
        problemDetails.Extensions[ProblemMembers.Errors] = messages;
        problemDetails.Extensions[ProblemMembers.ErrorCodes] = codes;
        AddErrorData(problemDetails, error);

        // Clients can read the code from this member instead of errorCodes, so it stays in the 2.x contract. It is also
        // the only thing that tells a Problem error from a Validation error, which has the same status, and
        // Vulthil.SharedKernel.Http reads it for that. TryAdd keeps a code that is named like one of the members above
        // from replacing that member.
        problemDetails.Extensions.TryAdd(error.Code, new[] { error.Description });

        return problemDetails;
    }

    private static void AddErrorData(ProblemDetails problemDetails, Error error)
    {
        if (ErrorRecords.IsPublic(error.GetType()))
        {
            problemDetails.Extensions[ProblemMembers.ErrorData] = new ErrorData(error);
        }
    }

    /// <summary>
    /// Groups the selected text of the errors by <see cref="Error.Field"/>, with the empty key for an error without a
    /// field. Both maps of a problem come from this grouping, so they have the same keys, and each key lists its values
    /// in the order of the errors.
    /// </summary>
    /// <param name="errors">The errors of a problem: the inner errors of a validation problem, or the one error.</param>
    /// <param name="select">The text to list for each error: its description or its code.</param>
    /// <returns>A map from each field to the selected texts of its errors.</returns>
    private static Dictionary<string, string[]> GroupByField(IEnumerable<Error> errors, Func<Error, string> select) =>
        errors
            .GroupBy(static error => error.Field ?? string.Empty, select, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);

    /// <summary>
    /// Maps an <see cref="ErrorType"/> to the HTTP status code used across both the typed-<see cref="IResult"/> and
    /// <see cref="IActionResult"/> problem-response paths.
    /// </summary>
    /// <param name="errorType">The error classification to map.</param>
    /// <returns>The corresponding HTTP status code.</returns>
    internal static int GetStatusCode(ErrorType errorType) => errorType switch
    {
        ErrorType.Validation => StatusCodes.Status400BadRequest,
        ErrorType.Problem => StatusCodes.Status400BadRequest,
        ErrorType.NotFound => StatusCodes.Status404NotFound,
        ErrorType.Conflict => StatusCodes.Status409Conflict,
        ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
        ErrorType.Forbidden => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status500InternalServerError,
    };
}
