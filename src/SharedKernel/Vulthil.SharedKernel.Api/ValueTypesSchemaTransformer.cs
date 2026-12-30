using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Completes the schemas of two kinds of values, because a client generator chooses the type of a value by the type and
/// the format of its schema. ASP.NET Core writes no type for an enum that is sent as text, and gives a
/// <see cref="decimal"/> the format of a <see cref="double"/>.
/// </summary>
/// <remarks>
/// A nullable enum shares the component schema of its value, and each use of the component says itself whether it can be
/// null. ASP.NET Core also keeps the null of the first use in the component, so every use would look nullable.
/// </remarks>
internal sealed class ValueTypesSchemaTransformer : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private const string DecimalFormat = "decimal";
    private const string NullableEnumKey = "Vulthil.NullableEnum";

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            Complete(visited.Schema, visited.TypeInfo.Type);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        // An inline schema keeps its null, because nothing else says that the value can be null. Only the complete document
        // shows which schemas are components.
        foreach (var schema in (document.Components?.Schemas?.Values ?? []).OfType<OpenApiSchema>().Where(IsNullableEnum))
        {
            schema.Type = JsonSchemaType.String;
            schema.Enum = [.. schema.Enum!.Where(static value => value is not null)];
        }

        return Task.CompletedTask;
    }

    private static void Complete(OpenApiSchema schema, Type type)
    {
        if (IsTextEnumWithoutType(schema))
        {
            schema.Type = JsonSchemaType.String;
            if (schema.Enum!.Any(static value => value is null))
            {
                schema.Type |= JsonSchemaType.Null;
                schema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
                schema.Metadata[NullableEnumKey] = true;
            }
        }

        if ((Nullable.GetUnderlyingType(type) ?? type) == typeof(decimal))
        {
            schema.Format = DecimalFormat;
        }
    }

    private static bool IsTextEnumWithoutType(OpenApiSchema schema) =>
        schema is { Type: null, Enum: { Count: > 0 } values }
        && values.Any(static value => value is not null)
        && values.All(static value => value is null || value.GetValueKind() == JsonValueKind.String);

    private static bool IsNullableEnum(OpenApiSchema schema) => schema.Metadata?.ContainsKey(NullableEnumKey) == true;
}
