using System.Reflection;
#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif
using Vulthil.Results;

namespace Vulthil.SharedKernel;

/// <summary>
/// Finds the error records that the error type of an <see cref="Outcome{TValue, TError}"/> lists. The API package writes
/// and documents the public ones, and the HTTP package reads them. Both compile this file, so they find the same records.
/// </summary>
internal static class ErrorRecords
{
    /// <summary>
    /// Returns every error record that <paramref name="errorType"/> lists: the cases of a union, the records that derive
    /// from a base record, or the record itself.
    /// </summary>
    public static IEnumerable<Type> Of(Type errorType)
    {
#if NET11_0_OR_GREATER
        if (IsUnion(errorType))
        {
            return UnionCasesOf(errorType).SelectMany(static unionCase => Of(unionCase.GetParameters()[0].ParameterType));
        }
#endif

        // Any record can derive from Error, so the errors behind Error itself are not known.
        if (errorType == typeof(Error))
        {
            return [];
        }

        var derivedRecords = errorType.IsSealed
            ? []
            : errorType.Assembly.GetTypes().Where(type => type.BaseType == errorType).SelectMany(Of);

        return errorType.IsAbstract ? derivedRecords : derivedRecords.Prepend(errorType);
    }

    /// <summary>
    /// Returns the records of <paramref name="errorType"/> that have a <see cref="PublicErrorAttribute"/>, by the name
    /// that a problem response uses for them.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two of the records have the same name.</exception>
    public static Dictionary<string, Type> PublicOf(Type errorType)
    {
        var records = Of(errorType).Where(IsPublic).Distinct().ToArray();
        if (records.GroupBy(static record => record.Name, StringComparer.Ordinal).FirstOrDefault(static sameName => sameName.Skip(1).Any()) is { } duplicates)
        {
            throw new InvalidOperationException(
                $"The error type '{errorType}' lists public error records with the same name: '{string.Join("', '", duplicates)}'. A problem response tells them apart by name, so rename one of them.");
        }

        return records.ToDictionary(static record => record.Name, StringComparer.Ordinal);
    }

    public static bool IsPublic(Type errorRecord) => errorRecord.IsDefined(typeof(PublicErrorAttribute), inherit: true);

#if NET11_0_OR_GREATER
    public static bool IsUnion(Type errorType) => errorType.IsAssignableTo(typeof(IUnion));

    public static IEnumerable<ConstructorInfo> UnionCasesOf(Type union) =>
        union.GetConstructors().Where(static constructor => constructor.GetParameters().Length == 1);
#endif
}
