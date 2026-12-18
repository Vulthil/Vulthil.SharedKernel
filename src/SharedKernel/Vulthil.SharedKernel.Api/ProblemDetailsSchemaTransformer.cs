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
        if (schema.Properties is not { } properties)
        {
            return Task.CompletedTask;
        }

        if (context.JsonTypeInfo.Type == typeof(HttpValidationProblemDetails)
            && properties.TryGetValue(CustomResults.ErrorsMember, out var errors))
        {
            properties[CustomResults.ErrorCodesMember] = errors;
        }
        else if (context.JsonTypeInfo.Type == typeof(ProblemDetails))
        {
            AddErrorMaps(properties);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Adds the <c>errors</c> and <c>errorCodes</c> members to the properties of a problem schema.
    /// </summary>
    /// <param name="properties">The properties of the problem schema.</param>
    internal static void AddErrorMaps(IDictionary<string, IOpenApiSchema> properties)
    {
        properties[CustomResults.ErrorsMember] = CreateErrorMapSchema();
        properties[CustomResults.ErrorCodesMember] = CreateErrorMapSchema();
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
