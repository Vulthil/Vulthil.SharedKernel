using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes a JSON polymorphic type as a base schema that the schemas of its cases inherit from. ASP.NET Core describes
/// it as a choice between the cases (<c>anyOf</c>), and NSwag then makes types without a common base and cannot read an
/// answer.
/// </summary>
internal sealed class PolymorphicTypesDocumentTransformer : IOpenApiDocumentTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var (name, schema) in document.Components?.Schemas ?? new Dictionary<string, IOpenApiSchema>())
        {
            if (schema is OpenApiSchema { Discriminator.PropertyName: { } discriminatorName } baseSchema
                && FindCases(baseSchema, discriminatorName, document) is { Count: > 0 } cases)
            {
                MakeBaseSchema(baseSchema, discriminatorName, [.. cases.Select(caseSchema => caseSchema.Properties![discriminatorName])]);
                foreach (var caseSchema in cases)
                {
                    // The base has the discriminator. In a case too, an NSwag client would send it two times.
                    caseSchema.Properties!.Remove(discriminatorName);
                    InheritFrom(new OpenApiSchemaReference(name, document), caseSchema);
                }
            }
            else if (schema is OpenApiSchema { AnyOf: null, Discriminator: { } discriminator } schemaWithoutCases)
            {
                schemaWithoutCases.Discriminator = WithoutMissingCases(discriminator, document);
            }
        }

        return Task.CompletedTask;
    }

    // When a case has no properties and no discriminator, any object is a value of the type, so the JSON schema leaves out
    // the cases. The discriminator still refers to a component for each of them.
    private static OpenApiDiscriminator? WithoutMissingCases(OpenApiDiscriminator discriminator, OpenApiDocument document) =>
        discriminator.Mapping?.Values.All(reference => document.Components?.Schemas?.ContainsKey(reference.Reference.Id ?? string.Empty) == true) == false
            ? null
            : discriminator;

    private static List<OpenApiSchema>? FindCases(OpenApiSchema baseSchema, string discriminatorName, OpenApiDocument document)
    {
        var cases = new List<OpenApiSchema>();
        foreach (var choice in baseSchema.AnyOf ?? [])
        {
            // A schema that allows no other properties would refuse the properties of a schema next to it, and a dictionary
            // with values of one type would read them as its values. A case without the discriminator is sent without it, so a
            // client could not find the case by it.
            if (choice is not OpenApiSchemaReference { Reference.Id: { } caseName }
                || document.Components?.Schemas?[caseName] is not OpenApiSchema { AdditionalPropertiesAllowed: true, Properties: { } properties } caseSchema
                || !AllowsAnyValue(caseSchema.AdditionalProperties)
                || !properties.ContainsKey(discriminatorName))
            {
                return null;
            }

            cases.Add(caseSchema);
        }

        return cases;
    }

    private static bool AllowsAnyValue(IOpenApiSchema? additionalProperties) =>
        additionalProperties is null or OpenApiSchema { Type: null, Enum: null, AnyOf: null, OneOf: null, AllOf: null };

    private static void MakeBaseSchema(OpenApiSchema schema, string discriminatorName, IReadOnlyList<IOpenApiSchema> discriminators)
    {
        schema.AnyOf = null;
        schema.Type = JsonSchemaType.Object;
        schema.Properties ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
        schema.Properties[discriminatorName] = DescribeDiscriminator(discriminators);
    }

    // The mapping of the discriminator has each value as a text, also a number. When a type has both, only a list of the
    // values says which ones are numbers.
    private static OpenApiSchema DescribeDiscriminator(IReadOnlyList<IOpenApiSchema> discriminators)
    {
        var types = discriminators.Aggregate(default(JsonSchemaType), static (types, discriminator) => types | (discriminator.Type ?? JsonSchemaType.String));
        var schema = new OpenApiSchema { Type = types };
        if (types == (JsonSchemaType.String | JsonSchemaType.Integer))
        {
            schema.Enum = [.. discriminators.SelectMany(static discriminator => discriminator.Enum ?? [])];
        }

        return schema;
    }

    private static void InheritFrom(OpenApiSchemaReference baseReference, OpenApiSchema schema)
    {
        var ownMembers = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = schema.Required,
            Properties = schema.Properties,
            AdditionalProperties = schema.AdditionalProperties,
        };
        schema.Type = null;
        schema.Required = null;
        schema.Properties = null;
        schema.AdditionalProperties = null;
        schema.AllOf = [baseReference, ownMembers];
    }
}
