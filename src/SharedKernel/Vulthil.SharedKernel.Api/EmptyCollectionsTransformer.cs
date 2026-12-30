using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the lists and dictionaries that ASP.NET Core leaves empty. For a collection that comes a second time, the
/// JSON schema points to the first one. ASP.NET Core does not follow a pointer that is inside a schema that another pointer
/// leads to, and ASP.NET Core 10 cannot follow a pointer into the cases of a JSON polymorphic type (<c>anyOf</c>). It then
/// writes a schema that allows any value.
/// </summary>
internal sealed class EmptyCollectionsTransformer : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private readonly ConditionalWeakTable<OpenApiDocument, List<VisitedSchema>> _collections = [];

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Document is { } document)
        {
            _collections.GetOrCreateValue(document).AddRange(VisitedSchema.Of(schema, context).Where(IsCollection));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        if (_collections.TryGetValue(document, out var collections))
        {
            var describedCollections = collections.Where(IsDescribed).ToLookup(PointerKeyOf, static collection => collection.Schema);
            foreach (var collection in collections.Where(IsEmpty))
            {
                if (describedCollections[PointerKeyOf(collection)].FirstOrDefault() is { } describedCollection)
                {
                    Describe(collection.Schema, describedCollection, document);
                }
            }
        }

        return Task.CompletedTask;
    }

    private static bool IsCollection(VisitedSchema visited) => visited.TypeInfo.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary;

    // A collection that is a case can have its type in the schema around it, or be an object that contains the items. It is
    // not empty, and no other schema can be a copy of it.
    private static bool IsDescribed(VisitedSchema collection) =>
        collection.Schema.Type?.HasFlag(collection.TypeInfo.Kind == JsonTypeInfoKind.Dictionary ? JsonSchemaType.Object : JsonSchemaType.Array) == true;

    private static bool IsEmpty(VisitedSchema collection) =>
        collection.Schema is { Type: null, Items: null, AdditionalProperties: null, Properties: null };

    // The JSON schema points only to a schema of the same type in the same property, or outside a property.
    private static (Type Type, JsonPropertyInfo? Property) PointerKeyOf(VisitedSchema collection) => (collection.TypeInfo.Type, collection.Property);

    private static void Describe(OpenApiSchema emptyCollection, OpenApiSchema describedCollection, OpenApiDocument document)
    {
        // ASP.NET Core leaves the types inline in a schema that is not in the document, and the described collection can be there.
        describedCollection.Items = MoveToComponents(describedCollection.Items, document);
        describedCollection.AdditionalProperties = MoveToComponents(describedCollection.AdditionalProperties, document);

        // A type without a component that contains a list of itself has no end, so that list stays empty.
        if (Contains(describedCollection, emptyCollection))
        {
            return;
        }

        // The two share the schema of their items and not a copy of it, because it can contain an empty collection too.
        emptyCollection.Type = describedCollection.Type;
        emptyCollection.Items = describedCollection.Items;
        emptyCollection.AdditionalProperties = describedCollection.AdditionalProperties;
    }

    private static IOpenApiSchema? MoveToComponents(IOpenApiSchema? schema, OpenApiDocument document) =>
        schema is null ? null : document.MoveToComponents(schema);

    private static bool Contains(OpenApiSchema schema, OpenApiSchema wanted)
    {
        // Collections share their items, so the same schema can be there many times.
        var found = new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance);
        var remaining = new Stack<OpenApiSchema>([schema]);
        while (remaining.TryPop(out var current))
        {
            foreach (var inner in InlineSchemasIn(current).Where(found.Add))
            {
                remaining.Push(inner);
            }
        }

        return found.Contains(wanted);
    }

    private static IEnumerable<OpenApiSchema> InlineSchemasIn(OpenApiSchema schema)
    {
        IEnumerable<IOpenApiSchema?>?[] inner =
            [schema.Properties?.Values, schema.AnyOf, schema.OneOf, schema.AllOf, [schema.Items, schema.AdditionalProperties]];

        return inner.SelectMany(static schemas => schemas ?? []).OfType<OpenApiSchema>();
    }
}
