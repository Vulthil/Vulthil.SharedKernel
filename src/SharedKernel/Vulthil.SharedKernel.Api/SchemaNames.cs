using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Names the component schemas of one OpenAPI document, so that no two types share a schema. ASP.NET Core names a schema
/// by the short name of its type and keeps only the first schema with a name, so the <c>Request</c> records of two
/// endpoints would both be described by the first one.
/// </summary>
/// <remarks>
/// A nested type gets the names of the types around it in front of its own name. Every other type keeps the name that
/// ASP.NET Core gives it, and so does a case of a JSON polymorphic type that is nested in that type: ASP.NET Core itself
/// puts the name of the polymorphic type in front of it. A name that another type already has gets a number.
/// </remarks>
internal sealed class SchemaNames
{
    private readonly ConcurrentDictionary<string, object> _owners = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the name of the component schema of a type, or <see langword="null"/> when the document writes the schema
    /// inline. A type always gets the same name.
    /// </summary>
    public string? NameOf(JsonTypeInfo typeInfo)
    {
        if (OpenApiOptions.CreateDefaultSchemaReferenceId(typeInfo) is not { } defaultName)
        {
            return null;
        }

        // A nullable value type shares the schema of its value: the document marks the place that uses it as nullable.
        var type = Nullable.GetUnderlyingType(typeInfo.Type) ?? typeInfo.Type;
        if (HasFixedSchema(type, defaultName))
        {
            return defaultName;
        }

        var needsQualifiedName = HasNestedType(type) && !IsNestedInItsPolymorphicType(type, typeInfo.Options);

        return Reserve(needsQualifiedName ? QualifiedNameOf(type) : defaultName, type);
    }

    /// <summary>
    /// Returns the name of a case of a JSON polymorphic type. ASP.NET Core puts the name of the polymorphic type in front of
    /// it to make the name of the component.
    /// </summary>
    /// <param name="polymorphicType">The polymorphic type.</param>
    /// <param name="polymorphicTypeName">The name of the component schema of the polymorphic type.</param>
    /// <param name="caseType">The type of the case.</param>
    /// <param name="defaultName">
    /// The name that the case has already, or <see langword="null"/> for a type that the document writes inline in any other
    /// place, such as a list.
    /// </param>
    public string NameOfCase(JsonTypeInfo polymorphicType, string polymorphicTypeName, Type caseType, string? defaultName)
    {
        defaultName ??= IsNestedInItsPolymorphicType(caseType, polymorphicType.Options) ? SimpleNameOf(caseType) : QualifiedNameOf(caseType);

        return Reserve(polymorphicTypeName + defaultName, (polymorphicType.Type, caseType))[polymorphicTypeName.Length..];
    }

    /// <summary>
    /// Takes a component name for the schema of a type. Returns <see langword="false"/> when the name belongs to another
    /// type.
    /// </summary>
    public bool TryReserve(string name, Type owner) => TryReserveFor(name, owner);

    private bool TryReserveFor(string name, object owner) => _owners.GetOrAdd(name, owner).Equals(owner);

    private string Reserve(string name, object owner)
    {
        var number = 1;
        var uniqueName = name;
        while (!TryReserveFor(uniqueName, owner))
        {
            number++;
            uniqueName = $"{name}{number}";
        }

        return uniqueName;
    }

    // ASP.NET Core leaves the type arguments out of the name only when they do not change the schema: every
    // JsonPatchDocument<T> has the one schema of a JSON Patch document.
    private static bool HasFixedSchema(Type type, string defaultName) =>
        type.IsGenericType && !defaultName.Contains("Of", StringComparison.Ordinal);

    private static bool IsNestedInItsPolymorphicType(Type type, JsonSerializerOptions options) =>
        type.DeclaringType is { } outerType
        && outerType.IsAssignableFrom(type)
        && options.TryGetTypeInfo(outerType, out var outerTypeInfo)
        && outerTypeInfo.PolymorphismOptions?.DerivedTypes.Any(derived => derived.DerivedType == type) == true;

    private static bool HasNestedType(Type type) =>
        type.IsNested
        || type.GetElementType() is { } elementType && HasNestedType(elementType)
        || type.GenericTypeArguments.Any(HasNestedType);

    private static string QualifiedNameOf(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } valueType)
        {
            return QualifiedNameOf(valueType);
        }

        if (type.GetElementType() is { } elementType)
        {
            return $"ArrayOf{QualifiedNameOf(elementType)}";
        }

        var name = OuterNamesOf(type) + SimpleNameOf(type);

        return type.IsGenericType
            ? $"{name}Of{string.Join("And", type.GenericTypeArguments.Select(QualifiedNameOf))}"
            : name;
    }

    private static string OuterNamesOf(Type type) =>
        type.DeclaringType is { } outerType ? OuterNamesOf(outerType) + SimpleNameOf(outerType) : string.Empty;

    // The compiler gives an anonymous type a name such as <>f__AnonymousType0`2, which is not a valid component name.
    private static string SimpleNameOf(Type type) =>
        type.Name.StartsWith("<>", StringComparison.Ordinal) ? "AnonymousType" : type.Name.Split('`')[0];
}
