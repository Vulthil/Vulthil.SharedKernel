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

    // The inline schema of a nullable type has no type in three forms, and each of them allows null: any value, an enum
    // with null as one of its values, and a choice with null.
    private static bool AllowsNull(IOpenApiSchema schema) =>
        schema is OpenApiSchema inlineSchema && inlineSchema.Type?.HasFlag(JsonSchemaType.Null) != false;
}
