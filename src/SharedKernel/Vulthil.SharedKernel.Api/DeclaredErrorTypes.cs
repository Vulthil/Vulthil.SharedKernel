using System.Reflection;
#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Finds the error records that the error type of an <see cref="Outcome{TValue, TError}"/> lists, and reads the
/// classification that each one declares with an <see cref="ErrorTypeAttribute"/>.
/// </summary>
internal static class DeclaredErrorTypes
{
    public static IEnumerable<ErrorType> Of(Type errorType) =>
        ErrorRecordsOf(errorType).Select(GetDeclaredErrorType).Distinct();

    private static IEnumerable<Type> ErrorRecordsOf(Type errorType)
    {
#if NET11_0_OR_GREATER
        if (errorType.IsAssignableTo(typeof(IUnion)))
        {
            return errorType.GetConstructors()
                .Select(static constructor => constructor.GetParameters())
                .Where(static parameters => parameters.Length == 1)
                .SelectMany(static parameters => ErrorRecordsOf(parameters[0].ParameterType));
        }
#endif

        // Any record can derive from Error, so the errors behind Error itself are not known.
        if (errorType == typeof(Error))
        {
            return [];
        }

        var derivedRecords = errorType.IsSealed
            ? []
            : errorType.Assembly.GetTypes().Where(type => type.BaseType == errorType).SelectMany(ErrorRecordsOf);

        return errorType.IsAbstract ? derivedRecords : derivedRecords.Prepend(errorType);
    }

    private static ErrorType GetDeclaredErrorType(Type errorRecord) =>
        errorRecord.GetCustomAttribute<ErrorTypeAttribute>(inherit: true)?.ErrorType
            ?? throw new InvalidOperationException(
                $"The error record '{errorRecord}' does not declare its error type, so OpenAPI cannot document its status code. Add [ErrorType(...)] to it.");
}
