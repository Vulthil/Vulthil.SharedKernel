using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Handles otherwise-uncaught exceptions by writing an RFC 7807 <see cref="ProblemDetails"/> response and logging the
/// failure. An exception that carries an error (<see cref="IHasError"/>, such as a domain exception) is answered with
/// the problem response its error maps to — the same response a failed result with that error produces. A
/// <see cref="BadHttpRequestException"/>, which ASP.NET Core throws for a request it cannot read, is answered with its
/// own <see cref="BadHttpRequestException.StatusCode"/>. Every other exception is answered with a generic 500. The body
/// of these last two never includes the exception message.
/// </summary>
/// <param name="problemDetailsService">The service used to write the problem-details response.</param>
/// <param name="logger">The logger used to record the exception.</param>
internal sealed class GlobalExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var problemDetails = CreateProblemDetails(exception);
        var statusCode = GetStatusCode(problemDetails);

        Log(httpContext, exception, statusCode);

        httpContext.Response.StatusCode = statusCode;

        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = problemDetails,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Decides whether <see cref="ExceptionHandlerMiddleware"/> leaves out its own diagnostics, such as its
    /// "unhandled exception" error log. It leaves them out when an <see cref="IExceptionHandler"/> answered the request,
    /// as ASP.NET Core does by default, and also for a client error that this handler has logged as a warning but did not
    /// answer, because the client does not accept JSON. A response with a server error keeps the diagnostics.
    /// </summary>
    public static bool SuppressMiddlewareDiagnostics(ExceptionHandlerSuppressDiagnosticsContext context)
        => context.ExceptionHandledBy == ExceptionHandledType.ExceptionHandlerService
            || !IsServerError(context.HttpContext.Response.StatusCode)
                && !IsServerError(GetStatusCode(CreateProblemDetails(context.Exception)));

    private static bool IsServerError(int statusCode) => statusCode >= StatusCodes.Status500InternalServerError;

    private static int GetStatusCode(ProblemDetails problemDetails)
        => problemDetails.Status ?? StatusCodes.Status500InternalServerError;

    private static ProblemDetails CreateProblemDetails(Exception exception) => exception switch
    {
        IHasError { Error: { } error } => CustomResults.CreateProblemDetails(error),
        BadHttpRequestException badRequest => CreateBadRequestProblemDetails(badRequest),
        _ => CreateUnexpectedErrorProblemDetails(),
    };

    /// <summary>
    /// Creates a body with only a status code. The problem-details service adds the title and the type of that code, as
    /// it does for an empty error response. ASP.NET Core throws for a request that a minimal API cannot bind only when
    /// <c>RouteHandlerOptions.ThrowOnBadRequest</c> is on, as it is by default in Development, and otherwise sets the
    /// status code, so both ways give the client the same status code.
    /// </summary>
    private static ProblemDetails CreateBadRequestProblemDetails(BadHttpRequestException exception) => new()
    {
        Status = exception.StatusCode,
    };

    private static ProblemDetails CreateUnexpectedErrorProblemDetails() => new()
    {
        Title = "An unexpected error occurred",
        Status = StatusCodes.Status500InternalServerError,
        Type = "https://datatracker.ietf.org/doc/html/rfc9110#section-15.6.1"
    };

    /// <summary>
    /// Logs a server error at <see cref="LogLevel.Error"/>. A client error comes from the exception itself: from the error
    /// it carries, or from the status code of a bad request. The request was answered as designed, so the exception is
    /// logged at <see cref="LogLevel.Warning"/>.
    /// </summary>
    private void Log(HttpContext httpContext, Exception exception, int statusCode)
    {
        var sanitizedMethod = SanitizeForLog(httpContext.Request.Method);
        var sanitizedPath = SanitizeForLog(httpContext.GetRequestedPath().Value);

        if (!IsServerError(statusCode))
        {
            logger.LogWarning(
                exception,
                "Exception while processing {Method} {Path} answered with {StatusCode}",
                sanitizedMethod,
                sanitizedPath,
                statusCode);
            return;
        }

        logger.LogError(
            exception,
            "Unhandled exception while processing {Method} {Path}",
            sanitizedMethod,
            sanitizedPath);
    }

    private static string SanitizeForLog(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace("\u2028", string.Empty, StringComparison.Ordinal)
            .Replace("\u2029", string.Empty, StringComparison.Ordinal);
    }
}
