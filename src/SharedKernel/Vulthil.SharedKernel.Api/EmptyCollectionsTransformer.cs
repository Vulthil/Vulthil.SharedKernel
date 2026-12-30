#if !NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the lists and dictionaries that ASP.NET Core 10 leaves empty. For a collection that comes a second time, the
/// JSON schema can point to the first one. ASP.NET Core 10 cannot follow such a pointer into the cases of a JSON
/// polymorphic type (<c>anyOf</c>), and writes a schema that allows any value.
/// </summary>
/// <param name="options">The options of the document, which name the components.</param>
internal sealed class EmptyCollectionsTransformer(OpenApiOptions options) : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private readonly ConditionalWeakTable<OpenApiDocument, List<VisitedSchema>> _emptyCollections = [];

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Document is { } document)
        {
            // A schema gets its content only when the document is complete, because a type that contains a list of itself has
            // no end before its component exists.
            _emptyCollections.GetOrCreateValue(document).AddRange(VisitedSchema.Of(schema, context).Where(IsEmptyCollection));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        if (!_emptyCollections.TryGetValue(document, out var emptyCollections))
        {
            return;
        }

        // A schema that this loop asks for can add an empty collection to the list.
        foreach (var (schema, typeInfo, property) in emptyCollections.ToArray())
        {
            await DescribeAsync(schema, typeInfo, document, context, cancellationToken).ConfigureAwait(false);
            if (property is { IsGetNullable: true } or { IsSetNullable: true })
            {
                schema.Type |= JsonSchemaType.Null;
            }
        }
    }

    private static bool IsEmptyCollection(VisitedSchema visited) => visited.Schema.Type is null && IsCollection(visited.TypeInfo);

    private static bool IsCollection(JsonTypeInfo typeInfo) => typeInfo.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary;

    private async Task DescribeAsync(
        OpenApiSchema schema,
        JsonTypeInfo typeInfo,
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        var elementTypeInfo = typeInfo.Options.GetTypeInfo(typeInfo.ElementType!);
        var element = await CreateElementAsync(elementTypeInfo, document, context, cancellationToken).ConfigureAwait(false);
        if (Nullable.GetUnderlyingType(elementTypeInfo.Type) is not null)
        {
            element = element.AllowNull();
        }

        if (typeInfo.Kind == JsonTypeInfoKind.Dictionary)
        {
            schema.Type = JsonSchemaType.Object;
            schema.AdditionalProperties = element;
        }
        else
        {
            schema.Type = JsonSchemaType.Array;
            schema.Items = element;
        }
    }

    private async Task<IOpenApiSchema> CreateElementAsync(
        JsonTypeInfo typeInfo,
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (options.CreateSchemaReferenceId(typeInfo) is { } name && document.Components?.Schemas?.ContainsKey(name) == true)
        {
            return new OpenApiSchemaReference(name, document);
        }

        if (!IsCollection(typeInfo))
        {
            return await context.GetOrCreateSchemaAsync(typeInfo.Type, parameterDescription: null, cancellationToken).ConfigureAwait(false);
        }

        var collection = new OpenApiSchema();
        await DescribeAsync(collection, typeInfo, document, context, cancellationToken).ConfigureAwait(false);

        return collection;
    }
}
#endif
