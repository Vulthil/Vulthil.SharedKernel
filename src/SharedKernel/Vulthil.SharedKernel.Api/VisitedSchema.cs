using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// A schema that a schema transformer completes, and the type that it describes.
/// </summary>
/// <param name="Schema">The schema.</param>
/// <param name="TypeInfo">The JSON facts of the type.</param>
/// <param name="Property">The property that has the schema, or <see langword="null"/> for any other place.</param>
internal sealed record VisitedSchema(OpenApiSchema Schema, JsonTypeInfo TypeInfo, JsonPropertyInfo? Property)
{
    // A case of a JSON polymorphic type that is a list is an object, and this member has the items.
    private const string ItemsOfCaseMember = "$values";

    private const string VisitedKey = "Vulthil.Visited";

    /// <summary>
    /// The type of the items when the schema describes a list or a dictionary, also when that collection is a nullable
    /// struct.
    /// </summary>
    public Type? ElementType => ValueTypeInfo.ElementType;

    // The JSON facts of the type, or of the value when the type is a nullable struct.
    public JsonTypeInfo ValueTypeInfo =>
        Nullable.GetUnderlyingType(TypeInfo.Type) is { } valueType ? TypeInfo.Options.GetTypeInfo(valueType) : TypeInfo;

    // The cases of a JSON polymorphic type.
    public IEnumerable<VisitedSchema> Cases => TypeInfo.PolymorphismOptions is null ? [] : CaseSchemas().OfType<VisitedSchema>();

    // Creates a schema that allows any value. ASP.NET Core can give a new schema inside a nullable struct to the
    // transformers with the type of the struct, but this one describes no type, so they do not get it.
    public static OpenApiSchema CreateAnyValue() => new() { Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { [VisitedKey] = true } };

    // Returns the schema that ASP.NET Core gives to a transformer, and the schemas inside it that ASP.NET Core does not
    // give to a transformer. Inside a nullable struct that is a list, ASP.NET Core gives the items with the type of the
    // list. Such a schema came with the struct already, so it does not come again.
    public static IEnumerable<VisitedSchema> Of(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        if (schema.Metadata?.ContainsKey(VisitedKey) == true)
        {
            return [];
        }

        var visited = new VisitedSchema(schema, context.JsonTypeInfo, context.JsonPropertyInfo);
        VisitedSchema[] innerSchemas = [.. visited.UnvisitedSchemas().SelectMany(static inner => inner.WithInnerSchemas())];
        foreach (var innerSchema in innerSchemas.Select(static inner => inner.Schema))
        {
            innerSchema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
            innerSchema.Metadata[VisitedKey] = true;
        }

        return innerSchemas.Prepend(visited);
    }

    private IEnumerable<VisitedSchema> WithInnerSchemas() =>
        InnerSchemas().SelectMany(static inner => inner.WithInnerSchemas()).Prepend(this);

    // ASP.NET Core visits no schema inside a nullable struct or a C# union. In any other type it does not visit the last
    // case of a base class that is not a case itself, and the items of a case that is a list.
    private IEnumerable<VisitedSchema> UnvisitedSchemas()
    {
#if NET11_0_OR_GREATER
        if (TypeInfo.Kind == JsonTypeInfoKind.Union)
        {
            return InnerSchemas();
        }
#endif

        return Nullable.GetUnderlyingType(TypeInfo.Type) is null
            ? CaseSchemas().Skip(TypeInfo.PolymorphismOptions?.DerivedTypes.Count ?? 0).Concat(ItemsOfCaseSchemas()).OfType<VisitedSchema>()
            : InnerSchemas();
    }

    private IEnumerable<VisitedSchema> InnerSchemas()
    {
        var typeInfo = ValueTypeInfo;
        var properties = typeInfo.Properties.Select(property => Inner(FindProperty(property.Name), property.PropertyType, property));
        var elements = typeInfo.ElementType is { } elementType
            ? new[] { Inner(Schema.Items, elementType), Inner(Schema.AdditionalProperties, elementType) }
            : [];

        return properties.Concat(elements).Concat(CaseSchemas()).Concat(ItemsOfCaseSchemas()).OfType<VisitedSchema>();
    }

    private IEnumerable<VisitedSchema?> CaseSchemas() =>
        CaseTypesOf(ValueTypeInfo).Zip(Schema.AnyOf ?? [], (caseType, choice) => Inner(choice, caseType));

    private IEnumerable<VisitedSchema?> ItemsOfCaseSchemas() =>
        TypeInfo.Kind == JsonTypeInfoKind.Enumerable ? [Inner(FindProperty(ItemsOfCaseMember), TypeInfo.Type)] : [];

    private static IEnumerable<Type> CaseTypesOf(JsonTypeInfo typeInfo)
    {
#if NET11_0_OR_GREATER
        if (typeInfo is { Kind: JsonTypeInfoKind.Union, UnionCases: { } unionCases })
        {
            return unionCases.Select(static unionCase => unionCase.CaseType);
        }
#endif

        if (typeInfo.PolymorphismOptions is not { } polymorphism)
        {
            return [];
        }

        // The JSON schema has a base class that is not abstract as one more case.
        var cases = polymorphism.DerivedTypes.Select(static derived => derived.DerivedType);

        return typeInfo.Type.IsAbstract || cases.Contains(typeInfo.Type) ? cases : cases.Append(typeInfo.Type);
    }

    private IOpenApiSchema? FindProperty(string name) => Schema.Properties?.TryGetValue(name, out var schema) == true ? schema : null;

    private VisitedSchema? Inner(IOpenApiSchema? schema, Type type, JsonPropertyInfo? property = null) =>
        schema is OpenApiSchema inlineSchema ? new VisitedSchema(inlineSchema, TypeInfo.Options.GetTypeInfo(type), property) : null;
}
