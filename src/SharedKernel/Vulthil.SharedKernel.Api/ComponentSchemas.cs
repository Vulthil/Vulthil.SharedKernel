using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Moves the schemas that have a name from the place that uses them to the components of the document. ASP.NET Core does
/// this only for the schemas that it puts in the document itself. A schema that a transformer asks for has everything
/// inline: a type that contains itself then ends in a schema that allows any value, and the discriminator of a JSON
/// polymorphic type refers to components that the document does not have.
/// </summary>
/// <remarks>
/// The rules are the ones of ASP.NET Core, which reads them from the metadata of a schema. A type gets the same component
/// from here as from a normal answer, so it does not matter which of the two comes first in the document.
/// </remarks>
internal static class ComponentSchemas
{
    private const string NameKey = "x-schema-id";
    private const string UnionKey = "x-schema-is-union";
    private const string NullablePropertyKey = "x-is-nullable-property";
    private const string PropertyDescriptionKey = "x-ref-description";
    private const string PropertyDefaultKey = "x-ref-default";
    private const string PropertyDeprecatedKey = "x-ref-deprecated";

    /// <summary>
    /// Returns a reference to the component of the schema of a property, or the schema itself when it has no name. The
    /// schemas inside it move too. The null of a property is not in the component, because other places use the component
    /// too.
    /// </summary>
    public static IOpenApiSchema MovePropertyToComponents(this OpenApiDocument document, IOpenApiSchema property)
    {
        var schema = document.MoveToComponents(property);

        return IsMarked(property, NullablePropertyKey) ? schema.AllowNull() : schema;
    }

    /// <summary>
    /// Moves the schemas inside the schema to the components, and leaves the schema itself in its place.
    /// </summary>
    public static void MoveInnerSchemas(this OpenApiDocument document, OpenApiSchema schema) =>
        document.MoveInnerSchemas(schema, FindText(schema, NameKey));

    /// <summary>
    /// Returns the name of the schema, or <see langword="null"/> when it has no name. ASP.NET Core moves a schema with a name
    /// to the components.
    /// </summary>
    public static string? FindComponentName(this OpenApiSchema schema) => FindText(schema, NameKey) is { Length: > 0 } name ? name : null;

    /// <summary>
    /// Returns whether the schema has a name.
    /// </summary>
    public static bool HasComponentName(this OpenApiSchema schema) => schema.FindComponentName() is not null;

    /// <summary>
    /// Gives the schema a name, so that it moves to the components.
    /// </summary>
    public static void SetComponentName(this OpenApiSchema schema, string name)
    {
        schema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
        schema.Metadata[NameKey] = name;
    }

    /// <summary>
    /// Marks the schema of a property that can be null. Only a schema with a name has the mark, because any other schema has
    /// the null itself.
    /// </summary>
    public static void MarkNullableProperty(this OpenApiSchema property)
    {
        if (property.HasComponentName())
        {
            property.Metadata![NullablePropertyKey] = true;
        }
    }

    /// <summary>
    /// Marks the schema of a property with the default value of the property, for the reference to the component. A default
    /// value that the property already has as a mark stays.
    /// </summary>
    public static void MarkPropertyDefault(this OpenApiSchema property, JsonNode defaultValue) =>
        property.Metadata!.TryAdd(PropertyDefaultKey, defaultValue);

    private static IOpenApiSchema MoveToComponents(this OpenApiDocument document, IOpenApiSchema schema, string? polymorphicTypeName = null)
    {
        if (schema is not OpenApiSchema inlineSchema)
        {
            return schema;
        }

        var name = FindText(inlineSchema, NameKey);
        if (string.IsNullOrEmpty(name))
        {
            document.MoveInnerSchemas(inlineSchema, name: null);

            return inlineSchema;
        }

#if NET11_0_OR_GREATER
        // The schema of a case leaves its type to the schema around it. ASP.NET Core 11 adds the type to the component, and
        // ASP.NET Core 10 does not.
        inlineSchema.Type ??= inlineSchema.Properties is { Count: > 0 } ? JsonSchemaType.Object : null;
#endif

        // The component exists before its inner schemas move, because one of them can be the same type.
        var componentName = polymorphicTypeName + name;
        if (document.AddComponent(componentName, inlineSchema))
        {
            document.MoveInnerSchemas(inlineSchema, name);
        }

        return new OpenApiSchemaReference(componentName, document)
        {
            Description = FindText(inlineSchema, PropertyDescriptionKey),
            Default = Find(inlineSchema, PropertyDefaultKey) as JsonNode,
            Deprecated = IsMarked(inlineSchema, PropertyDeprecatedKey),
        };
    }

    private static void MoveInnerSchemas(this OpenApiDocument document, OpenApiSchema schema, string? name)
    {
        document.MoveItems(schema.AnyOf, IsMarked(schema, UnionKey) ? null : name);
        foreach (var (propertyName, property) in schema.Properties?.ToArray() ?? [])
        {
            schema.Properties![propertyName] = document.MovePropertyToComponents(property);
        }

        document.MoveItems(schema.AllOf);
        document.MoveItems(schema.OneOf);
        schema.AdditionalProperties = schema.AdditionalProperties is { } value ? document.MoveToComponents(value) : null;
        schema.Items = schema.Items is { } item ? document.MoveToComponents(item) : null;
    }

    private static void MoveItems(this OpenApiDocument document, IList<IOpenApiSchema>? schemas, string? polymorphicTypeName = null)
    {
        for (var index = 0; index < schemas?.Count; index++)
        {
            schemas[index] = document.MoveToComponents(schemas[index], polymorphicTypeName);
        }
    }

    private static bool IsMarked(IOpenApiSchema schema, string key) => Find(schema, key) is true;

    private static string? FindText(IOpenApiSchema schema, string key) => Find(schema, key) as string;

    private static object? Find(IOpenApiSchema schema, string key) =>
        schema is OpenApiSchema { Metadata: { } metadata } && metadata.TryGetValue(key, out var value) ? value : null;
}
