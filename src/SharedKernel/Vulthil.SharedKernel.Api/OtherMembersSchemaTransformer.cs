using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

// Describes that the JSON of a type can have members without a property, with any value. ASP.NET Core leaves this out for a
// type with `[JsonExtensionData]`, and for a case of a JSON polymorphic type that is a dictionary with values of any type.
// Both then look like a type without other members, and a generated client loses these members without an error.
internal sealed class OtherMembersSchemaTransformer : IOpenApiSchemaTransformer
{
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            foreach (var schemaWithOtherMembers in FindSchemasWithOtherMembers(visited))
            {
                schemaWithOtherMembers.AdditionalPropertiesAllowed = true;
                schemaWithOtherMembers.AdditionalProperties = VisitedSchema.CreateAnyValue();
            }
        }

        return Task.CompletedTask;
    }

    private static IEnumerable<OpenApiSchema> FindSchemasWithOtherMembers(VisitedSchema visited) => visited.Cases
        .Where(IsDictionaryOfAnyValue)
        .Concat(HasPropertiesAndExtensionData(visited) ? [visited] : [])
        .Select(static found => found.Schema);

    private static bool IsDictionaryOfAnyValue(VisitedSchema visited) =>
        visited is { TypeInfo.Kind: JsonTypeInfoKind.Dictionary, Schema.AdditionalProperties: null };

    // A client reads an object without properties as a map, so it has all members already. The standard for problem details
    // tells a client to ignore the members that it does not know, and each error answer of a document has this type.
    private static bool HasPropertiesAndExtensionData(VisitedSchema visited) =>
        visited.Schema is { Properties.Count: > 0 } or { AnyOf.Count: > 0 }
        && !typeof(ProblemDetails).IsAssignableFrom(visited.ValueTypeInfo.Type)
        && visited.ValueTypeInfo.Properties.Any(static property => property.IsExtensionData);
}
