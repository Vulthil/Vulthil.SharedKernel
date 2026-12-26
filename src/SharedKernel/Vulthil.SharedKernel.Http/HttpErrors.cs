using System.Net;
using System.Text.Json;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Http;

/// <summary>
/// The errors of an HTTP call that has no usable answer, and the reader for the error in an answer that failed.
/// </summary>
/// <remarks>
/// The errors with one of these codes have the type <see cref="ErrorType.Failure"/>. Their descriptions never contain the
/// address of the service, an exception message or the body, so it is safe to show them to a user or to answer another
/// request with them.
/// </remarks>
public static class HttpErrors
{
    /// <summary>
    /// The code of the error for a service that cannot be reached, for example because the connection is refused or a
    /// circuit breaker is open.
    /// </summary>
    public const string UnavailableCode = "Http.Unavailable";

    /// <summary>
    /// The code of the error for a service that does not answer in time.
    /// </summary>
    public const string TimeoutCode = "Http.Timeout";

    /// <summary>
    /// The code of the error for a successful answer that has no body, when the caller expects a value.
    /// </summary>
    public const string EmptyBodyCode = "Http.EmptyBody";

    /// <summary>
    /// The code of the error for a successful answer whose body is not the JSON of the value that the caller expects.
    /// </summary>
    public const string InvalidBodyCode = "Http.InvalidBody";

    internal static readonly Error Unavailable = Error.Failure(UnavailableCode, "The service could not be reached.");

    internal static readonly Error Timeout = Error.Failure(TimeoutCode, "The service did not answer in time.");

    internal static readonly Error EmptyBody = Error.Failure(EmptyBodyCode, "The service answered without a body.");

    internal static readonly Error InvalidBody = Error.Failure(InvalidBodyCode, "The service answered with a body that could not be read.");

    /// <summary>
    /// Reads the error of an answer that failed. Use it with a client that gives you the status code and the body and not
    /// the <see cref="HttpResponseMessage"/>, such as the exception of a generated client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A problem response of <c>Vulthil.SharedKernel.Api</c> gives the error that the service answered with: its code, its
    /// description, its field and its type. A validation problem gives a <see cref="ValidationError"/> with one error for
    /// each message, or the one validation error that the service answered with.
    /// </para>
    /// <para>
    /// Any other body gives an error with the code <c>Http.</c> and the status code, for example <c>Http.502</c>, and a
    /// type that fits the status code. Its description is the detail or the title when the body is a problem response of
    /// another service.
    /// </para>
    /// </remarks>
    /// <param name="statusCode">The status code of the answer.</param>
    /// <param name="body">The body of the answer.</param>
    /// <returns>The error.</returns>
    public static Error FromResponse(HttpStatusCode statusCode, string? body)
    {
        using var problem = ParseProblem(body);

        return Problem.Read(statusCode, problem?.RootElement).Error;
    }

    private static JsonDocument? ParseProblem(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
