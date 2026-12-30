using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes a file type that an endpoint names as its answer, such as <c>Produces&lt;FileContentHttpResult&gt;()</c>, as
/// binary content. ASP.NET Core can describe the properties of the type, but the answer is the file and never has them.
/// </summary>
internal sealed class FileTypesSchemaTransformer : IOpenApiSchemaTransformer
{
    private const string FileKey = "Vulthil.File";

    /// <summary>
    /// Creates the schema of a file.
    /// </summary>
    public static OpenApiSchema CreateFileSchema() => MakeFile(new OpenApiSchema());

    /// <summary>
    /// Returns whether a schema describes a file. ASP.NET Core writes an answer that can be null as a choice between null
    /// and the schema of the answer.
    /// </summary>
    public static bool IsFile(IOpenApiSchema? schema) =>
        schema is OpenApiSchema inlineSchema
        && (inlineSchema.Metadata?.ContainsKey(FileKey) == true || inlineSchema.OneOf?.Any(IsFile) == true);

    /// <summary>
    /// Returns whether an endpoint that answers with a value of the type sends a file.
    /// </summary>
    public static bool IsFileType(Type type) => typeof(IFileHttpResult).IsAssignableFrom(type) || typeof(FileResult).IsAssignableFrom(type);

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.JsonPropertyInfo is null && IsFileType(context.JsonTypeInfo.Type))
        {
            MakeFile(schema);
        }

        return Task.CompletedTask;
    }

    private static OpenApiSchema MakeFile(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.String;
        schema.Format = "binary";
        schema.Properties = null;
        schema.Required = null;
        schema.AdditionalPropertiesAllowed = true;

        // The old metadata has the component name. Without it, ASP.NET Core writes the schema inline, so the document gets
        // no component for the type.
        schema.Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { [FileKey] = true };

        return schema;
    }
}
