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

    /// <summary>
    /// Returns a reference to the component of the schema, or the schema itself when it has no name. The schemas inside it
    /// move too.
    /// </summary>
    public static IOpenApiSchema MoveToComponents(this OpenApiDocument document, IOpenApiSchema schema) =>
        document.MoveToComponents(schema, polymorphicTypeName: null);

    /// <summary>
    /// Does the same for the schema of a property. The null of a property is not in the component, because other places use
    /// the component too.
    /// </summary>
    public static IOpenApiSchema MovePropertyToComponents(this OpenApiDocument document, IOpenApiSchema property)
    {
        var schema = document.MoveToComponents(property);

        return IsMarked(property, NullablePropertyKey) ? schema.AllowNull() : schema;
    }

    private static IOpenApiSchema MoveToComponents(this OpenApiDocument document, IOpenApiSchema schema, string? polymorphicTypeName)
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

        return new OpenApiSchemaReference(componentName, document) { Description = FindText(inlineSchema, PropertyDescriptionKey) };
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
