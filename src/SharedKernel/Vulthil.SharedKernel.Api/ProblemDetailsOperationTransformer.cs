using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
// Microsoft.OpenApi 3 (the net11.0 dependency of Microsoft.AspNetCore.OpenApi) types a response's content entries as
// IOpenApiMediaType, which can be a component reference; Microsoft.OpenApi 2 (net10.0) types them as OpenApiMediaType.
#if NET11_0_OR_GREATER
using ContentMediaType = Microsoft.OpenApi.IOpenApiMediaType;
#else
using ContentMediaType = Microsoft.OpenApi.OpenApiMediaType;
#endif

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// An OpenAPI operation transformer that documents error responses as RFC 7807 ProblemDetails,
/// ensuring every operation advertises a <c>500</c> response served as <c>application/problem+json</c>
/// with a ProblemDetails schema attached.
/// </summary>
internal sealed class ProblemDetailsOperationTransformer : IOpenApiOperationTransformer
{
    private const string ProblemJsonMediaType = "application/problem+json";
    private const string ServerErrorStatusCode = "500";
    private const string ServerErrorDescription = "An unexpected error occurred. The response body is an RFC 7807 problem details document.";

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        operation.Responses ??= new OpenApiResponses();

        EnsureProblemDetailsResponse(operation.Responses, ServerErrorStatusCode, ServerErrorDescription);

        return Task.CompletedTask;
    }

    private static void EnsureProblemDetailsResponse(OpenApiResponses responses, string statusCode, string description)
    {
        var schema = CreateProblemDetailsSchema();

        if (responses.TryGetValue(statusCode, out var existingResponse))
        {
            if (existingResponse.Content is { } existingContent)
            {
                AddProblemJsonContent(existingContent, schema);
                return;
            }

            if (existingResponse is OpenApiResponse concreteResponse)
            {
                concreteResponse.Content = CreateProblemJsonContent(schema);
                return;
            }

            responses[statusCode] = new OpenApiResponse
            {
                Description = existingResponse.Description,
                Content = CreateProblemJsonContent(schema),
                Headers = existingResponse.Headers,
                Links = existingResponse.Links,
                Extensions = existingResponse.Extensions,
            };

            return;
        }

        responses[statusCode] = new OpenApiResponse
        {
            Description = description,
            Content = CreateProblemJsonContent(schema)
        };
    }

    private static Dictionary<string, ContentMediaType> CreateProblemJsonContent(OpenApiSchema schema)
    {
        var content = new Dictionary<string, ContentMediaType>(StringComparer.Ordinal);
        AddProblemJsonContent(content, schema);

        return content;
    }

    private static void AddProblemJsonContent(IDictionary<string, ContentMediaType> content, OpenApiSchema schema)
    {
        if (content.TryGetValue(ProblemJsonMediaType, out var mediaType))
        {
            // A component reference resolves its schema from the component, so only an inline media type gets one.
            if (mediaType is OpenApiMediaType { Schema: null } inlineMediaType)
            {
                inlineMediaType.Schema = schema;
            }

            return;
        }

        content[ProblemJsonMediaType] = new OpenApiMediaType { Schema = schema };
    }

    private static OpenApiSchema CreateProblemDetailsSchema()
    {
        var properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            ["type"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["title"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["instance"] = new OpenApiSchema { Type = JsonSchemaType.String },
        };

        // A Failure error is answered with a 500 that carries both error maps; an unexpected exception has neither.
        ProblemDetailsSchemaTransformer.AddErrorMaps(properties);

        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = properties,
            AdditionalPropertiesAllowed = true,
        };
    }
}
