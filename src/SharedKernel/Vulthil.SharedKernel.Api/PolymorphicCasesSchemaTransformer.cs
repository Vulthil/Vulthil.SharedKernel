using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

// Gives each case of a JSON polymorphic type a component that no other type has, and the discriminator of the type
// refers to it. ASP.NET Core has no name for a list or a dictionary, so the discriminator refers to the type itself for
// such a case. It puts the name of the type in front of the name of a case, and that can be the name of another type.
internal sealed class PolymorphicCasesSchemaTransformer(SchemaNames schemaNames) : IOpenApiSchemaTransformer
{
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            NameCases(visited.Schema, visited.TypeInfo);
        }

        return Task.CompletedTask;
    }

    private void NameCases(OpenApiSchema schema, JsonTypeInfo typeInfo)
    {
        if (typeInfo.PolymorphismOptions is not { } polymorphism
            || schema.AnyOf is not { } choices
            || schema.FindComponentName() is not { } typeName)
        {
            return;
        }

        // The mapping has each value as a text, so 1 and "1" have the same place there. The schema of each case has its value
        // too, and the discriminator would lead a client to the wrong case.
        if (HasValuesWithTheSameText(polymorphism))
        {
            schema.Discriminator = null;
        }

        // The last choice is the type itself when it is not abstract and not one of its own cases.
        var cases = polymorphism.DerivedTypes.Append(new JsonDerivedType(typeInfo.Type));
        foreach (var (derivedType, choice) in cases.Zip(choices))
        {
            var discriminator = derivedType.TypeDiscriminator is { } value ? $"{value}" : null;
            if (choice is not OpenApiSchema caseSchema || caseSchema.FindComponentName() is null && discriminator is null)
            {
                continue;
            }

            var caseName = schemaNames.NameOfCase(typeInfo, typeName, derivedType.DerivedType, caseSchema.FindComponentName());
            caseSchema.SetComponentName(caseName);
            if (discriminator is not null && schema.Discriminator?.Mapping is { } mapping)
            {
                mapping[discriminator] = new OpenApiSchemaReference(typeName + caseName);
            }
        }
    }

    private static bool HasValuesWithTheSameText(JsonPolymorphismOptions polymorphism)
    {
        var texts = polymorphism.DerivedTypes
            .Select(static derived => derived.TypeDiscriminator)
            .OfType<object>()
            .Select(static value => $"{value}")
            .ToList();

        return texts.Distinct(StringComparer.Ordinal).Count() < texts.Count;
    }
}
