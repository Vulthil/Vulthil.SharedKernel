using System.Net;
using System.Text.Json;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Http;

/// <summary>
/// What a problem response says about the error of a failed request.
/// </summary>
/// <param name="Error">The error, without the own properties of its record.</param>
/// <param name="ErrorData">The name and the own properties of the error record, when the service made it public.</param>
internal sealed record Problem(Error Error, JsonElement? ErrorData)
{
    /// <summary>
    /// Reads the answer of a failed request. The body can be anything, because a proxy or another service can answer too.
    /// </summary>
    /// <param name="statusCode">The status code of the answer.</param>
    /// <param name="body">The body, or <see langword="null"/> when it is not JSON.</param>
    public static Problem Read(HttpStatusCode statusCode, JsonElement? body)
    {
        var fallbackCode = $"Http.{(int)statusCode}";
        if (body is not { ValueKind: JsonValueKind.Object } problem)
        {
            return new Problem(CreateError(GetErrorType(statusCode), fallbackCode, DescribeStatus(statusCode)), ErrorData: null);
        }

        var entries = ReadEntries(problem, fallbackCode);
        var errorType = GetErrorType(statusCode, problem, entries);
        var detail = GetText(problem, "detail");

        return new Problem(
            errorType == ErrorType.Validation && !IsSingleError(entries, detail)
                ? new ValidationError(entries.Select(static entry => CreateError(ErrorType.Validation, entry.Code, entry.Message, entry.Field)))
                : CreateSingleError(),
            FindErrorData(problem));

        Error CreateSingleError()
        {
            var entry = entries.FirstOrDefault();
            var description = detail ?? entry?.Message ?? GetText(problem, "title") ?? DescribeStatus(statusCode);

            return CreateError(errorType, entry?.Code ?? fallbackCode, description, entry?.Field);
        }
    }

    private static JsonElement? FindErrorData(JsonElement problem) =>
        problem.TryGetProperty(ProblemMembers.ErrorData, out var errorData) && errorData.ValueKind == JsonValueKind.Object ? errorData : null;

    /// <summary>
    /// Finds the type of an error with a <c>400</c>, which the API uses for two types. A Problem error has a member with
    /// the name of its code, and a Validation error does not.
    /// </summary>
    private static ErrorType GetErrorType(HttpStatusCode statusCode, JsonElement problem, List<Entry> entries) =>
        statusCode == HttpStatusCode.BadRequest && entries.Count > 0 && !HasCodeMember(problem, entries[0])
            ? ErrorType.Validation
            : GetErrorType(statusCode);

    private static ErrorType GetErrorType(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableContent => ErrorType.Problem,
        HttpStatusCode.Unauthorized => ErrorType.Unauthorized,
        HttpStatusCode.Forbidden => ErrorType.Forbidden,
        HttpStatusCode.NotFound => ErrorType.NotFound,
        HttpStatusCode.Conflict => ErrorType.Conflict,
        _ => ErrorType.Failure,
    };

    private static bool HasCodeMember(JsonElement problem, Entry entry) =>
        problem.TryGetProperty(entry.Code, out var member) && ReadTexts(member) is [var message] && message == entry.Message;

    /// <summary>
    /// A validation error that is not a <see cref="ValidationError"/> has its own description as the detail of the problem,
    /// and a <see cref="ValidationError"/> has a general one.
    /// </summary>
    private static bool IsSingleError(List<Entry> entries, string? detail) => entries is [var entry] && entry.Message == detail;

    private static List<Entry> ReadEntries(JsonElement problem, string fallbackCode)
    {
        var entries = new List<Entry>();
        if (!problem.TryGetProperty(ProblemMembers.Errors, out var errors) || errors.ValueKind != JsonValueKind.Object)
        {
            return entries;
        }

        problem.TryGetProperty(ProblemMembers.ErrorCodes, out var errorCodes);
        foreach (var field in errors.EnumerateObject())
        {
            var codes = errorCodes.ValueKind == JsonValueKind.Object && errorCodes.TryGetProperty(field.Name, out var fieldCodes)
                ? ReadTexts(fieldCodes)
                : [];
            entries.AddRange(ReadTexts(field.Value).Select((message, index) =>
                new Entry(field.Name.Length == 0 ? null : field.Name, codes.ElementAtOrDefault(index) ?? fallbackCode, message)));
        }

        return entries;
    }

    private static string[] ReadTexts(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array
            ? [.. element.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()!)]
            : [];

    private static string? GetText(JsonElement problem, string member) =>
        problem.TryGetProperty(member, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private static string DescribeStatus(HttpStatusCode statusCode) => $"The service answered with the status code {(int)statusCode}.";

    private static Error CreateError(ErrorType errorType, string code, string description, string? field = null)
    {
        var error = errorType switch
        {
            ErrorType.Validation => Error.Validation(code, description),
            ErrorType.Problem => Error.Problem(code, description),
            ErrorType.NotFound => Error.NotFound(code, description),
            ErrorType.Conflict => Error.Conflict(code, description),
            ErrorType.Unauthorized => Error.Unauthorized(code, description),
            ErrorType.Forbidden => Error.Forbidden(code, description),
            _ => Error.Failure(code, description),
        };

        return field is null ? error : error with { Field = field };
    }

    private sealed record Entry(string? Field, string Code, string Message);
}
