using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Http;

/// <summary>
/// Turns the error data of a problem response back into one of the error records that <typeparamref name="TError"/> lists.
/// </summary>
/// <typeparam name="TError">The error type of an <see cref="Outcome{TValue, TError}"/>.</typeparam>
internal static class ErrorRecordReader<TError>
    where TError : notnull
{
    private static readonly Lazy<Dictionary<string, Type>> _records = new(static () => ErrorRecords.PublicOf(typeof(TError)));

    /// <summary>
    /// Reads the error record.
    /// </summary>
    /// <returns><see langword="false"/> when the problem has no error data, <typeparamref name="TError"/> does not list its
    /// record, or the data does not fit the record.</returns>
    public static bool TryRead(Problem problem, JsonSerializerOptions options, [NotNullWhen(true)] out TError? error)
    {
        error = default;
        if (problem.ErrorData is not { } errorData
            || !errorData.TryGetProperty(ProblemMembers.ErrorDataType, out var name)
            || name.ValueKind != JsonValueKind.String
            || !_records.Value.TryGetValue(name.GetString()!, out var record))
        {
            return false;
        }

        try
        {
            var value = WithInheritedProperties(problem.Error, errorData, options).Deserialize(record, options)!;
#if NET11_0_OR_GREATER
            value = ToErrorType(typeof(TError), value);
#endif
            error = (TError)value;

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds the properties that the API leaves out of the error data, because a record can take them in its constructor,
    /// and <see cref="Error.Field"/> can have a value on every record.
    /// </summary>
    private static JsonObject WithInheritedProperties(Error error, JsonElement errorData, JsonSerializerOptions options)
    {
        var properties = JsonSerializer.SerializeToNode(error, options)!.AsObject();
        foreach (var property in errorData.EnumerateObject().Where(static property => property.Name != ProblemMembers.ErrorDataType))
        {
            properties[property.Name] = JsonSerializer.SerializeToNode(property.Value, options);
        }

        return properties;
    }

#if NET11_0_OR_GREATER
    private static object ToErrorType(Type errorType, object record)
    {
        if (!ErrorRecords.IsUnion(errorType))
        {
            return record;
        }

        var unionCase = ErrorRecords.UnionCasesOf(errorType)
            .First(constructor => ErrorRecords.Of(constructor.GetParameters()[0].ParameterType).Contains(record.GetType()));

        return unionCase.Invoke([ToErrorType(unionCase.GetParameters()[0].ParameterType, record)]);
    }
#endif
}
