using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

internal static class NullableSchemaExtensions
{
    /// <summary>
    /// Returns a schema that allows null too, in the form that ASP.NET Core uses for a property.
    /// </summary>
    public static IOpenApiSchema AllowNull(this IOpenApiSchema schema) => AllowsNull(schema)
        ? schema
        : new OpenApiSchema { OneOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, schema] };

    // The inline schema of a nullable type has no type in two forms, and both allow null: any value, and a choice with null.
    public static bool AllowsNull(this IOpenApiSchema schema) =>
        schema is OpenApiSchema inlineSchema && inlineSchema.Type?.HasFlag(JsonSchemaType.Null) != false;
}
