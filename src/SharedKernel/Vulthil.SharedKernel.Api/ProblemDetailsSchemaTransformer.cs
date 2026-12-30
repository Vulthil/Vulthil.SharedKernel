using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Documents the <c>errors</c> and <c>errorCodes</c> members that <see cref="CustomResults"/> adds to every problem
/// for an error: the generated <see cref="HttpValidationProblemDetails"/> schema gets <c>errorCodes</c> with the same
/// shape as its <c>errors</c> map, and the generated <see cref="ProblemDetails"/> schema gets both maps, because each
/// maps a field to a list of strings.
/// </summary>
internal sealed class ProblemDetailsSchemaTransformer : IOpenApiSchemaTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            AddErrorMembers(visited);
        }

        return Task.CompletedTask;
    }

    private static void AddErrorMembers(VisitedSchema visited)
    {
        if (visited.Schema.Properties is not { } properties)
        {
            return;
        }

        if (visited.TypeInfo.Type == typeof(HttpValidationProblemDetails)
            && properties.TryGetValue(ProblemMembers.Errors, out var errors))
        {
            properties[ProblemMembers.ErrorCodes] = errors;
        }
        else if (visited.TypeInfo.Type == typeof(ProblemDetails))
        {
            AddErrorMaps(properties);
        }
    }

    private static void AddErrorMaps(IDictionary<string, IOpenApiSchema> properties)
    {
        properties[ProblemMembers.Errors] = CreateErrorMapSchema();
        properties[ProblemMembers.ErrorCodes] = CreateErrorMapSchema();
    }

    private static OpenApiSchema CreateErrorMapSchema() => new()
    {
        Type = JsonSchemaType.Object,
        AdditionalProperties = new OpenApiSchema
        {
            Type = JsonSchemaType.Array,
            Items = new OpenApiSchema { Type = JsonSchemaType.String },
        },
    };
}
