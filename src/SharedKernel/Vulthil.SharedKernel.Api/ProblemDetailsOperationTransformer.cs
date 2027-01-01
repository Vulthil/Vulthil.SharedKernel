using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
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
/// with the ProblemDetails component as its schema. An operation that needs a login also gets a <c>401</c>, and a
/// <c>403</c> when its policy can refuse a user who has a login.
/// </summary>
/// <remarks>
/// The operations refer to one component, because a client generator makes a new type for each schema that is written
/// inline.
/// </remarks>
/// <param name="options">The options of the document, which name the component.</param>
internal sealed class ProblemDetailsOperationTransformer(OpenApiOptions options) : IOpenApiOperationTransformer
{
    private const string ProblemJsonMediaType = "application/problem+json";
    private const string UnauthorizedStatusCode = "401";
    private const string UnauthorizedDescription = "The request has no valid login. The response body is an RFC 7807 problem details document.";
    private const string ForbiddenStatusCode = "403";
    private const string ForbiddenDescription = "The login has no permission for this operation. The response body is an RFC 7807 problem details document.";
    private const string ServerErrorStatusCode = "500";
    private const string ServerErrorDescription = "An unexpected error occurred. The response body is an RFC 7807 problem details document.";

    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        operation.Responses ??= new OpenApiResponses();

        var authorization = await OperationAuthorization.FindAsync(context.Description.ActionDescriptor, context.ApplicationServices).ConfigureAwait(false);
        if (authorization.Failure is { } failure)
        {
            context.ApplicationServices.GetService<ILogger<ProblemDetailsOperationTransformer>>()?.LogWarning(
                "The OpenAPI document cannot show the exact login rules of {Method} {Path}: {Reason}",
                context.Description.HttpMethod,
                context.Description.RelativePath,
                failure);
        }

        if (authorization.NeedsLogin && !HasBody(operation.Responses, UnauthorizedStatusCode))
        {
            await DescribeProblemAsync(operation.Responses, UnauthorizedStatusCode, UnauthorizedDescription, context, cancellationToken).ConfigureAwait(false);
        }

        if (authorization.CanRefuseUser && !HasBody(operation.Responses, ForbiddenStatusCode))
        {
            await DescribeProblemAsync(operation.Responses, ForbiddenStatusCode, ForbiddenDescription, context, cancellationToken).ConfigureAwait(false);
        }

        await DescribeProblemAsync(operation.Responses, ServerErrorStatusCode, ServerErrorDescription, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells if the operation describes the body of the response itself.
    /// </summary>
    private static bool HasBody(OpenApiResponses responses, string statusCode) =>
        responses.TryGetValue(statusCode, out var response) && response.Content?.Values.Any(static mediaType => mediaType.Schema is not null) == true;

    private async Task DescribeProblemAsync(
        OpenApiResponses responses,
        string statusCode,
        string description,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var content = GetOrAddContent(responses, statusCode, description);

        if (!content.TryGetValue(ProblemJsonMediaType, out var mediaType))
        {
            content[ProblemJsonMediaType] = new OpenApiMediaType
            {
                Schema = await GetProblemDetailsSchemaAsync(context, cancellationToken).ConfigureAwait(false),
            };
        }
        else if (mediaType is OpenApiMediaType { Schema: null } inlineMediaType)
        {
            // A media type that is a component reference has the schema of the component, so only an inline one gets it.
            inlineMediaType.Schema = await GetProblemDetailsSchemaAsync(context, cancellationToken).ConfigureAwait(false);
        }
    }

    private static IDictionary<string, ContentMediaType> GetOrAddContent(OpenApiResponses responses, string statusCode, string description)
    {
        if (responses.TryGetValue(statusCode, out var response) && response.Content is { } existingContent)
        {
            return existingContent;
        }

        var content = new Dictionary<string, ContentMediaType>(StringComparer.Ordinal);
        if (response is OpenApiResponse inlineResponse)
        {
            inlineResponse.Content = content;
        }
        else
        {
            responses[statusCode] = new OpenApiResponse
            {
                Description = response?.Description ?? description,
                Content = content,
                Headers = response?.Headers,
                Links = response?.Links,
                Extensions = response?.Extensions,
            };
        }

        return content;
    }

    private async Task<IOpenApiSchema> GetProblemDetailsSchemaAsync(OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var document = context.Document ?? throw new InvalidOperationException("The OpenAPI operation has no document.");
        var serializerOptions = context.ApplicationServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var problemType = typeof(ProblemDetails);
        var schema = await context.GetOrCreateSchemaAsync(problemType, parameterDescription: null, cancellationToken).ConfigureAwait(false);

        // The caller of AddOpenApiServices can replace the names, and can have this schema written inline.
        if (options.CreateSchemaReferenceId(serializerOptions.GetTypeInfo(problemType)) is not { } name)
        {
            return schema;
        }

        document.AddComponent(name, schema);

        return new OpenApiSchemaReference(name, document);
    }
}
