using System.Reflection;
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
/// describes such an answer without content, and a file type that the endpoint names, such as
/// <c>Produces&lt;FileContentHttpResult&gt;()</c>, as JSON. A generated client then has no file.
/// </summary>
/// <remarks>
/// The media type is a range, because only the running endpoint knows the media type of its file. An endpoint that
/// describes its content itself keeps that description.
/// </remarks>
internal sealed class FileAnswersOperationTransformer : IOpenApiOperationTransformer
{
    private const string AnyMediaType = "*/*";
    private const string SerializerMediaType = "application/json";
    private const string SuccessStatusCode = "200";
    private const string SuccessDescription = "OK";

    /// <inheritdoc />
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var response in operation.Responses?.Values.OfType<OpenApiResponse>() ?? [])
        {
            if (response.Content is { } content && content.Values.Any(static mediaType => HasFile(mediaType.Schema)))
            {
                RemoveJsonWithoutSchema(content);
                ReplaceMediaTypesOfSerializers(content);
            }
        }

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

        inlineResponse.Content ??= new Dictionary<string, ContentMediaType>(StringComparer.Ordinal);
        RemoveJsonWithoutSchema(inlineResponse.Content);

        // The JSON content can only be another answer of the endpoint. Any other media type is the one of the file.
        if (inlineResponse.Content.Keys.All(IsJson))
        {
            inlineResponse.Content[AnyMediaType] = CreateFileContent();
        }
    }

    /// <summary>
    /// Removes the JSON content that a <c>[Produces]</c> attribute adds to every answer of a controller. The attribute sets
    /// the media type of a value, and a file keeps its own.
    /// </summary>
    private static void RemoveJsonWithoutSchema(IDictionary<string, ContentMediaType> content)
    {
        foreach (var (mediaType, _) in content.Where(static content => content.Value.Schema is null && IsJson(content.Key)).ToArray())
        {
            content.Remove(mediaType);
        }
    }

    /// <summary>
    /// Gives a file that the endpoint names without a media type its own content. ASP.NET Core describes it with the media
    /// types of the serializers, and <c>application/json</c> is always one of them.
    /// </summary>
    private static void ReplaceMediaTypesOfSerializers(IDictionary<string, ContentMediaType> content)
    {
        var files = content.Where(static content => HasFile(content.Value.Schema)).ToArray();
        if (!Array.Exists(files, static file => file.Key.Split(';')[0].Trim().Equals(SerializerMediaType, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        foreach (var (mediaType, file) in files)
        {
            if (FindOtherAnswers(file.Schema) is { Count: > 0 } otherAnswers && file is OpenApiMediaType sharedContent)
            {
                sharedContent.Schema = otherAnswers is [var otherAnswer] ? otherAnswer : new OpenApiSchema { AnyOf = otherAnswers };
            }
            else
            {
                content.Remove(mediaType);
            }
        }

        content[AnyMediaType] = CreateFileContent();
    }

    // Several answers with one status code and one media type are a choice between their schemas.
    private static bool HasFile(IOpenApiSchema? schema) =>
        FileTypesSchemaTransformer.IsFile(schema) || schema is OpenApiSchema { AnyOf: { } answers } && answers.Any(FileTypesSchemaTransformer.IsFile);

    private static List<IOpenApiSchema> FindOtherAnswers(IOpenApiSchema? schema) =>
        [.. (schema?.AnyOf ?? []).Where(static answer => !FileTypesSchemaTransformer.IsFile(answer))];

    private static bool IsJson(string mediaType) => mediaType.EndsWith("json", StringComparison.OrdinalIgnoreCase);

    private static OpenApiMediaType CreateFileContent() => new() { Schema = FileTypesSchemaTransformer.CreateFileSchema() };

    private static MethodInfo? FindHandler(OpenApiOperationTransformerContext context) =>
        context.Description.ActionDescriptor is ControllerActionDescriptor action
            ? action.MethodInfo
            : context.Description.ActionDescriptor.EndpointMetadata.OfType<MethodInfo>().FirstOrDefault();

    /// <summary>
    /// Finds a file in the type itself, and in a type around it such as <see cref="Task{TResult}"/> or a choice of results.
    /// </summary>
    private static bool CanBeFile(Type type) =>
        FileTypesSchemaTransformer.IsFileType(type) || type.GenericTypeArguments.Any(CanBeFile);
}
