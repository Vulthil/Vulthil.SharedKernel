using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
#if NET11_0_OR_GREATER
using ContentMediaType = Microsoft.OpenApi.IOpenApiMediaType;
#else
using ContentMediaType = Microsoft.OpenApi.OpenApiMediaType;
#endif

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the file that an endpoint answers with, such as <c>TypedResults.File</c>, as binary content. ASP.NET Core
/// describes such an answer without content, and a generated client then has no file.
/// </summary>
/// <remarks>
/// The media type is a range, because only the running endpoint knows the media type of its file. An endpoint that
/// describes its content itself keeps that description.
/// </remarks>
internal sealed class FileAnswersOperationTransformer : IOpenApiOperationTransformer
{
    private const string AnyMediaType = "*/*";
    private const string SuccessStatusCode = "200";
    private const string SuccessDescription = "OK";

    /// <inheritdoc />
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (FindHandler(context) is { } handler && CanBeFile(handler.ReturnType))
        {
            DescribeFile(operation.Responses ??= []);
        }

        return Task.CompletedTask;
    }

    private static void DescribeFile(OpenApiResponses responses)
    {
        if (!responses.TryGetValue(SuccessStatusCode, out var response))
        {
            responses[SuccessStatusCode] = response = new OpenApiResponse { Description = SuccessDescription };
        }

        if (response is not OpenApiResponse inlineResponse)
        {
            return;
        }

        // The JSON content can only be another answer of the endpoint. Any other media type is the one of the file.
        inlineResponse.Content ??= new Dictionary<string, ContentMediaType>(StringComparer.Ordinal);
        if (inlineResponse.Content.Keys.All(static mediaType => mediaType.EndsWith("json", StringComparison.OrdinalIgnoreCase)))
        {
            inlineResponse.Content[AnyMediaType] = new OpenApiMediaType
            {
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
            };
        }
    }

    private static MethodInfo? FindHandler(OpenApiOperationTransformerContext context) =>
        context.Description.ActionDescriptor is ControllerActionDescriptor action
            ? action.MethodInfo
            : context.Description.ActionDescriptor.EndpointMetadata.OfType<MethodInfo>().FirstOrDefault();

    /// <summary>
    /// Finds a file in the type itself, and in a type around it such as <see cref="Task{TResult}"/> or a choice of results.
    /// </summary>
    private static bool CanBeFile(Type type) =>
        typeof(IFileHttpResult).IsAssignableFrom(type)
        || typeof(FileResult).IsAssignableFrom(type)
        || type.GenericTypeArguments.Any(CanBeFile);
}
