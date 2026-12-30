using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Completes the schemas of two kinds of values, because a client generator chooses the type of a value by the type and
/// the format of its schema. ASP.NET Core writes no type for an enum that is sent as text, and gives a
/// <see cref="decimal"/> the format of a <see cref="double"/>.
/// </summary>
internal sealed class ValueTypesSchemaTransformer : IOpenApiSchemaTransformer
{
    private const string DecimalFormat = "decimal";

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            Complete(visited.Schema, visited.TypeInfo.Type);
        }

        return Task.CompletedTask;
    }

    private static void Complete(OpenApiSchema schema, Type type)
    {
        if (IsTextEnumWithoutType(schema))
        {
            schema.Type = JsonSchemaType.String;
        }

        if ((Nullable.GetUnderlyingType(type) ?? type) == typeof(decimal))
        {
            schema.Format = DecimalFormat;
        }
    }

    private static bool IsTextEnumWithoutType(OpenApiSchema schema) =>
        schema is { Type: null, Enum: { Count: > 0 } values }
        && values.All(static value => value?.GetValueKind() == JsonValueKind.String);
}
