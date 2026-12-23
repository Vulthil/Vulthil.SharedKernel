using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Provides extension methods for converting <see cref="Outcome{TValue, TError}"/> values to HTTP responses. A failed
/// outcome gets the same problem response as a failed <see cref="Result"/> with the same error (see
/// <see cref="CustomResults.Problem"/>).
/// </summary>
public static class OutcomeHttpExtensions
{
    /// <summary>
    /// Converts an outcome to a typed <see cref="IResult"/>: <c>200 OK</c> with the value on success, otherwise the
    /// problem response for the error. Both members document themselves for OpenAPI (see
    /// <see cref="ProblemHttpResult{TError}"/>).
    /// </summary>
    public static Results<Ok<TValue>, ProblemHttpResult<TError>> ToIResult<TValue, TError>(this Outcome<TValue, TError> outcome)
        where TValue : notnull
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.IsSuccess)
        {
            return TypedResults.Ok((TValue)outcome.Value);
        }

        return new ProblemHttpResult<TError>(outcome.Error);
    }

    /// <summary>
    /// Converts an outcome without a value to a typed <see cref="IResult"/>: <c>204 No Content</c> on success, otherwise
    /// the problem response for the error. Both members document themselves for OpenAPI (see
    /// <see cref="ProblemHttpResult{TError}"/>).
    /// </summary>
    public static Results<NoContent, ProblemHttpResult<TError>> ToIResult<TError>(this Outcome<Success, TError> outcome)
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.IsSuccess)
        {
            return TypedResults.NoContent();
        }

        return new ProblemHttpResult<TError>(outcome.Error);
    }

    /// <summary>
    /// Converts an outcome to a typed <see cref="IResult"/>: <c>201 Created</c> with the value and a <c>Location</c> for
    /// the named route on success, otherwise the problem response for the error. Both members document themselves for
    /// OpenAPI (see <see cref="ProblemHttpResult{TError}"/>).
    /// </summary>
    public static Results<CreatedAtRoute<TValue>, ProblemHttpResult<TError>> ToCreatedAtRouteHttpResult<TValue, TError>(this Outcome<TValue, TError> outcome, string? routeName = null, Func<TValue, object?>? routeValueFactory = null)
        where TValue : notnull
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.IsSuccess)
        {
            var value = (TValue)outcome.Value;
            return TypedResults.CreatedAtRoute(value, routeName, routeValueFactory?.Invoke(value));
        }

        return new ProblemHttpResult<TError>(outcome.Error);
    }

    /// <summary>
    /// Converts an outcome to an <see cref="IActionResult"/>, returning 200 OK with the value on success. An
    /// <see cref="IActionResult"/> does not document its responses; declare them with
    /// <see cref="ProducesErrorAttribute"/>, or return the typed result of
    /// <see cref="ToIResult{TValue, TError}(Outcome{TValue, TError})"/> from the action.
    /// </summary>
    public static IActionResult ToActionResult<TValue, TError>(this Outcome<TValue, TError> outcome, ControllerBase controller)
        where TValue : notnull
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(controller);

        return outcome.IsSuccess ? controller.Ok(outcome.Value) : outcome.Error.ToActionResult(controller);
    }

    /// <summary>
    /// Converts an outcome without a value to an <see cref="IActionResult"/>, returning 204 No Content on success. An
    /// <see cref="IActionResult"/> does not document its responses; declare them with
    /// <see cref="ProducesErrorAttribute"/>, or return the typed result of
    /// <see cref="ToIResult{TError}(Outcome{Success, TError})"/> from the action.
    /// </summary>
    public static IActionResult ToActionResult<TError>(this Outcome<Success, TError> outcome, ControllerBase controller)
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(controller);

        return outcome.IsSuccess ? controller.NoContent() : outcome.Error.ToActionResult(controller);
    }

    /// <inheritdoc cref="ToActionResult{TValue, TError}(Outcome{TValue, TError}, ControllerBase)"/>
    public static async Task<IActionResult> ToActionResultAsync<TValue, TError>(this Task<Outcome<TValue, TError>> outcomeTask, ControllerBase controller)
        where TValue : notnull
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcomeTask);
        ArgumentNullException.ThrowIfNull(controller);

        return (await outcomeTask.ConfigureAwait(false)).ToActionResult(controller);
    }

    /// <inheritdoc cref="ToActionResult{TError}(Outcome{Success, TError}, ControllerBase)"/>
    public static async Task<IActionResult> ToActionResultAsync<TError>(this Task<Outcome<Success, TError>> outcomeTask, ControllerBase controller)
        where TError : notnull
    {
        ArgumentNullException.ThrowIfNull(outcomeTask);
        ArgumentNullException.ThrowIfNull(controller);

        return (await outcomeTask.ConfigureAwait(false)).ToActionResult(controller);
    }
}
