using System.Reflection;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Reads the classification that each error record of an <see cref="Outcome{TValue, TError}"/> declares with an
/// <see cref="ErrorTypeAttribute"/>.
/// </summary>
internal static class DeclaredErrorTypes
{
    public static IEnumerable<ErrorType> Of(Type errorType) =>
        ErrorRecords.Of(errorType).Select(DeclaredBy).Distinct();

    public static ErrorType DeclaredBy(Type errorRecord) =>
        errorRecord.GetCustomAttribute<ErrorTypeAttribute>(inherit: true)?.ErrorType
            ?? throw new InvalidOperationException(
                $"The error record '{errorRecord}' does not declare its error type, so OpenAPI cannot document its status code. Add [ErrorType(...)] to it.");
}
