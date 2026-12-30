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
    /// <summary>
    /// The type of the items when the schema describes a list or a dictionary, also when that collection is a nullable
    /// struct.
    /// </summary>
    public Type? ElementType => ValueTypeInfo.ElementType;

    private JsonTypeInfo ValueTypeInfo =>
        Nullable.GetUnderlyingType(TypeInfo.Type) is { } valueType ? TypeInfo.Options.GetTypeInfo(valueType) : TypeInfo;

    /// <summary>
    /// Returns the schema that ASP.NET Core gives to a transformer. ASP.NET Core does not visit the schemas inside a
    /// nullable struct or a C# union, so for such a type the answer has them too.
    /// </summary>
    public static IEnumerable<VisitedSchema> Of(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        var visited = new VisitedSchema(schema, context.JsonTypeInfo, context.JsonPropertyInfo);

        return HasUnvisitedSchemas(context.JsonTypeInfo) ? visited.WithInnerSchemas() : [visited];
    }

    /// <summary>
    /// Returns this schema and all inline schemas inside it.
    /// </summary>
    public IEnumerable<VisitedSchema> WithInnerSchemas() =>
        InnerSchemas().SelectMany(static inner => inner.WithInnerSchemas()).Prepend(this);

    private IEnumerable<VisitedSchema> InnerSchemas()
    {
        var typeInfo = ValueTypeInfo;
        var properties = typeInfo.Properties.Select(property => Inner(FindProperty(property.Name), property.PropertyType, property));
        var elements = typeInfo.ElementType is { } elementType
            ? new[] { Inner(Schema.Items, elementType), Inner(Schema.AdditionalProperties, elementType) }
            : [];
        var cases = CaseTypesOf(typeInfo).Zip(Schema.AnyOf ?? [], (caseType, choice) => Inner(choice, caseType));

        return properties.Concat(elements).Concat(cases).OfType<VisitedSchema>();
    }

    private static bool HasUnvisitedSchemas(JsonTypeInfo typeInfo)
    {
#if NET11_0_OR_GREATER
        if (typeInfo.Kind == JsonTypeInfoKind.Union)
        {
            return true;
        }
#endif

        return Nullable.GetUnderlyingType(typeInfo.Type) is not null;
    }

    private static IEnumerable<Type> CaseTypesOf(JsonTypeInfo typeInfo)
    {
#if NET11_0_OR_GREATER
        if (typeInfo is { Kind: JsonTypeInfoKind.Union, UnionCases: { } unionCases })
        {
            return unionCases.Select(static unionCase => unionCase.CaseType);
        }
#endif

        return typeInfo.PolymorphismOptions?.DerivedTypes.Select(static derived => derived.DerivedType) ?? [];
    }

    private IOpenApiSchema? FindProperty(string name) => Schema.Properties?.TryGetValue(name, out var schema) == true ? schema : null;

    private VisitedSchema? Inner(IOpenApiSchema? schema, Type type, JsonPropertyInfo? property = null) =>
        schema is OpenApiSchema inlineSchema ? new VisitedSchema(inlineSchema, TypeInfo.Options.GetTypeInfo(type), property) : null;
}
