#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Completes the schemas of C# unions. The JSON of a union with a case that can be null, such as
/// <c>union Payment(Money?, Refusal)</c>, can be <c>null</c>. The case shares the component schema of its value, and ASP.NET
/// Core keeps no null for it, so the union looks as if it is never null.
/// </summary>
internal sealed class UnionsTransformer : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private readonly ConditionalWeakTable<OpenApiDocument, List<OpenApiSchema>> _nullableUnions = [];

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            if (visited.ValueTypeInfo is not { Kind: JsonTypeInfoKind.Union, UnionCases: { } cases })
            {
                continue;
            }

            CompleteTypes(visited.Schema);
            if (cases.Any(static unionCase => unionCase.IsNullable) && context.Document is { } document)
            {
                _nullableUnions.GetOrCreateValue(document).Add(visited.Schema);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        // Only the complete document shows which cases are references, and a reference does not have the null of the case.
        if (_nullableUnions.TryGetValue(document, out var unions))
        {
            foreach (var union in unions)
            {
                AllowNull(union);
            }

            new OpenApiWalker(new RepeatedNullRemover([.. unions])).Walk(document);
        }

        return Task.CompletedTask;
    }

    private static void CompleteTypes(OpenApiSchema union)
    {
        RemoveTypeWithOnlyNull(union);
        foreach (var unionCase in (union.AnyOf ?? []).OfType<OpenApiSchema>())
        {
            RemoveTypeWithOnlyNull(unionCase);

            // Cases with the same type leave it to the union. A component needs its own, because other places use it too.
            if (unionCase.HasComponentName())
            {
                unionCase.Type ??= union.Type & ~JsonSchemaType.Null;
            }
        }
    }

    // The JSON schema adds null to the type of a case that can be null, also when the schema of the case has no type: an
    // enum that is sent as text, or a union of several types. The schema then allows only null.
    private static void RemoveTypeWithOnlyNull(OpenApiSchema schema) => schema.Type = schema.Type == JsonSchemaType.Null ? null : schema.Type;

    private static void AllowNull(OpenApiSchema union)
    {
        if (union.Type is not null)
        {
            union.Type |= JsonSchemaType.Null;
        }

        if (union.AnyOf is { } cases && !cases.Any(static unionCase => unionCase.AllowsNull()))
        {
            cases.Add(new OpenApiSchema { Type = JsonSchemaType.Null });
        }
    }

    /// <summary>
    /// Removes the null from a choice between null and a union that allows null itself, such as for <c>Payment?</c>. A choice
    /// permits only one match, so with both of them it does not permit null.
    /// </summary>
    private sealed class RepeatedNullRemover(HashSet<IOpenApiSchema> nullableUnions) : OpenApiVisitorBase
    {
        public override void Visit(IOpenApiSchema schema)
        {
            if (schema is OpenApiSchema { OneOf: [OpenApiSchema { Type: JsonSchemaType.Null }, OpenApiSchemaReference { RecursiveTarget: { } target }] choices }
                && nullableUnions.Contains(target))
            {
                choices.RemoveAt(0);
            }
        }
    }
}
#endif
