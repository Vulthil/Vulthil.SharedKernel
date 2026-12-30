using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the types that ASP.NET Core leaves empty. For a type that comes a second time, the JSON schema points to the
/// first one. ASP.NET Core does not follow a pointer that is inside a schema that another pointer leads to, and ASP.NET
/// Core 10 cannot follow a pointer into the cases of a JSON polymorphic type (<c>anyOf</c>). It then writes a schema that
/// allows any value, and that schema is the component of the type when it comes before the described one.
/// </summary>
internal sealed class EmptySchemasTransformer : IOpenApiSchemaTransformer, IOpenApiDocumentTransformer
{
    private const string CaseKey = "Vulthil.Case";

    private readonly ConditionalWeakTable<OpenApiDocument, List<VisitedSchema>> _schemas = [];

    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Document is { } document)
        {
            var schemas = _schemas.GetOrCreateValue(document);
            foreach (var visited in VisitedSchema.Of(schema, context).Where(HasPointer))
            {
                schemas.Add(visited);
                MarkCases(visited.Schema);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        if (!_schemas.TryGetValue(document, out var schemas))
        {
            return;
        }

        await CreateMissingSchemasAsync(schemas, context, cancellationToken).ConfigureAwait(false);
        var describedSchemas = schemas.Where(IsDescribed).ToLookup(PointerKeyOf, static visited => visited.Schema);
        var emptySchemas = schemas.FindAll(IsEmpty);

        // The description of a type can bring other components to the document, and they can be empty too.
        while (TakeSchemasIn(document, emptySchemas) is { Count: > 0 } schemasInDocument)
        {
            foreach (var visited in schemasInDocument)
            {
                var candidates = describedSchemas[PointerKeyOf(visited)].Concat(describedSchemas[(visited.TypeInfo.Type, null)]);
                if (candidates.FirstOrDefault() is { } describedSchema)
                {
                    Describe(visited, describedSchema, document);
                }
            }
        }
    }

    // When a case has no properties and no discriminator, any object is a value of the type, so the JSON schema leaves out
    // the cases. A pointer into one of them then leads nowhere, and no schema describes the type of that pointer. A schema
    // that ASP.NET Core creates here comes back to this transformer, which adds it to the list.
    private static async Task CreateMissingSchemasAsync(List<VisitedSchema> schemas, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        var createdTypes = new HashSet<Type>();
        while (FindMissingTypes(schemas).FirstOrDefault(createdTypes.Add) is { } type)
        {
            await context.GetOrCreateSchemaAsync(type, parameterDescription: null, cancellationToken).ConfigureAwait(false);
        }
    }

    private static List<Type> FindMissingTypes(List<VisitedSchema> schemas)
    {
        var describedPointers = schemas.Where(IsDescribed).Select(PointerKeyOf).ToHashSet();

        return [.. schemas
            .Where(visited => IsEmpty(visited) && !describedPointers.Contains(PointerKeyOf(visited)) && !describedPointers.Contains((visited.TypeInfo.Type, null)))
            .Select(static visited => visited.TypeInfo.Type)];
    }

    // The JSON schema has no pointer to a simple value or to a type with a converter.
    private static bool HasPointer(VisitedSchema visited) => visited.TypeInfo.Kind != JsonTypeInfoKind.None;

    private static void MarkCases(OpenApiSchema schema)
    {
        foreach (var caseSchema in (schema.AnyOf ?? []).OfType<OpenApiSchema>())
        {
            caseSchema.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal);
            caseSchema.Metadata[CaseKey] = true;
        }
    }

    private static bool IsEmpty(VisitedSchema visited) =>
        visited.Schema is { Type: null, Properties: null, Items: null, AdditionalProperties: null, AnyOf: null };

    // A case can have the discriminator, or its type in the schema around it, so no other schema is a copy of it.
    private static bool IsDescribed(VisitedSchema visited) =>
        !IsEmpty(visited) && visited.Schema.Metadata?.ContainsKey(CaseKey) != true;

    // The JSON schema points only to a schema of the same type in the same property, or outside a property.
    private static (Type Type, JsonPropertyInfo? Property) PointerKeyOf(VisitedSchema visited) => (visited.TypeInfo.Type, visited.Property);

    private static List<VisitedSchema> TakeSchemasIn(OpenApiDocument document, List<VisitedSchema> schemas)
    {
        // A schema with a name that is not a component is not in the document: a reference to the component is in its place.
        var components = new HashSet<IOpenApiSchema>(document.Components?.Schemas?.Values ?? [], ReferenceEqualityComparer.Instance);
        var schemasInDocument = schemas.FindAll(IsInDocument);
        schemas.RemoveAll(IsInDocument);

        return schemasInDocument;

        bool IsInDocument(VisitedSchema visited) => !visited.Schema.HasComponentName() || components.Contains(visited.Schema);
    }

    private static void Describe(VisitedSchema empty, OpenApiSchema describedSchema, OpenApiDocument document)
    {
        var emptySchema = empty.Schema;

        // ASP.NET Core leaves the types inline in a schema that is not in the document, and the described schema can be there.
        document.MoveInnerSchemas(describedSchema);

        // A type without a component that contains itself has no end, so the inner one stays empty.
        if (Contains(describedSchema, emptySchema))
        {
            return;
        }

        // The two share their inner schemas and not a copy of them, because an inner schema can be empty too.
        emptySchema.Type = empty.Property?.IsGetNullable == true && !emptySchema.HasComponentName()
            ? describedSchema.Type | JsonSchemaType.Null
            : describedSchema.Type;
        emptySchema.Required = describedSchema.Required;
        emptySchema.Properties = describedSchema.Properties;
        emptySchema.Items = describedSchema.Items;
        emptySchema.AdditionalProperties = describedSchema.AdditionalProperties;
        emptySchema.AdditionalPropertiesAllowed = describedSchema.AdditionalPropertiesAllowed;
        emptySchema.AnyOf = describedSchema.AnyOf;
        emptySchema.Discriminator = describedSchema.Discriminator;
    }

    private static bool Contains(OpenApiSchema schema, OpenApiSchema wanted)
    {
        // Schemas share their inner schemas, so the same schema can be there many times.
        var found = new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance);
        var remaining = new Stack<OpenApiSchema>([schema]);
        while (remaining.TryPop(out var current))
        {
            foreach (var inner in InlineSchemasIn(current).Where(found.Add))
            {
                remaining.Push(inner);
            }
        }

        return found.Contains(wanted);
    }

    private static IEnumerable<OpenApiSchema> InlineSchemasIn(OpenApiSchema schema)
    {
        IEnumerable<IOpenApiSchema?>?[] inner =
            [schema.Properties?.Values, schema.AnyOf, schema.OneOf, schema.AllOf, [schema.Items, schema.AdditionalProperties]];

        return inner.SelectMany(static schemas => schemas ?? []).OfType<OpenApiSchema>();
    }
}
