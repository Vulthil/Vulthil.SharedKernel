using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the null items of a list and the null values of a dictionary. A nullable struct or enum shares the component
/// schema of its value, and ASP.NET Core marks only a property as nullable, so an item looks as if it is never null.
/// </summary>
internal sealed class NullItemsTransformer : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private readonly ConditionalWeakTable<OpenApiDocument, List<OpenApiSchema>> _collections = [];

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Document is { } document)
        {
            // The items get their choice only when the document is complete. In this step, ASP.NET Core would give the choice
            // to the other transformers in place of the schema of the item.
            _collections.GetOrCreateValue(document).AddRange(VisitedSchema.Of(schema, context).Where(HasNullableItems).Select(static visited => visited.Schema));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        if (_collections.TryGetValue(document, out var collections))
        {
            foreach (var collection in collections)
            {
                collection.Items = collection.Items?.AllowNull();
                collection.AdditionalProperties = collection.AdditionalProperties?.AllowNull();
            }
        }

        return Task.CompletedTask;
    }

    private static bool HasNullableItems(VisitedSchema visited) =>
        visited.ElementType is { } elementType && Nullable.GetUnderlyingType(elementType) is not null;
}
