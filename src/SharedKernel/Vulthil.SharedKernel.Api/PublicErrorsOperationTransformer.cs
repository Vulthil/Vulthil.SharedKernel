using System.Globalization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Documents the <c>errorData</c> member of a problem response. Each public error record gets a component schema with its
/// name as the <c>$type</c> and its own properties, and each problem response lists the records that its status code can
/// carry, so a generated client gets one type for each error.
/// </summary>
/// <remarks>
/// The record schemas have one base schema, and a status code with several records declares the member with that base. The
/// list of the records is a rule next to it, because NSwag reads a member with a <c>oneOf</c> as the first schema of the
/// list, and then cannot read an answer with another record.
/// </remarks>
/// <param name="schemaNames">The names of the component schemas in the document.</param>
internal sealed class PublicErrorsOperationTransformer(SchemaNames schemaNames) : IOpenApiOperationTransformer
{
    private const string ErrorRecordKey = "Vulthil.ErrorRecord";
    private const string BaseSchemaName = "ErrorData";

    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        foreach (var errors in context.Description.ActionDescriptor.EndpointMetadata.OfType<PublicErrorsMetadata>())
        {
            if (FindProblemContent(operation, errors.StatusCode) is not { Schema: { } problemSchema } content)
            {
                continue;
            }

            content.Schema = new OpenApiSchema
            {
                AllOf = [problemSchema, .. await CreateErrorDataSchemasAsync(errors.ErrorRecords, context, cancellationToken).ConfigureAwait(false)],
            };
        }
    }

    private static OpenApiMediaType? FindProblemContent(OpenApiOperation operation, int statusCode) =>
        operation.Responses is { } responses
        && responses.TryGetValue(statusCode.ToString(CultureInfo.InvariantCulture), out var response)
        && response.Content is { } content
        && content.TryGetValue(ProblemHttpResult<object>.ProblemJsonContentType, out var mediaType)
        && mediaType is OpenApiMediaType inlineMediaType
            ? inlineMediaType
            : null;

    private async Task<IReadOnlyList<OpenApiSchema>> CreateErrorDataSchemasAsync(
        IReadOnlyList<Type> errorRecords,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var document = context.Document ?? throw new InvalidOperationException("The OpenAPI operation has no document.");
        var baseReference = AddComponent(document, BaseSchemaName, typeof(Error), CreateBaseSchema());
        var recordsWithBase = baseReference.Discriminator!.Mapping!;

        var records = new Dictionary<string, OpenApiSchemaReference>(StringComparer.Ordinal);
        foreach (var errorRecord in errorRecords)
        {
            var schema = await CreateRecordSchemaAsync(errorRecord, document, context, cancellationToken).ConfigureAwait(false);

            // The base finds a record by its simple name, so only the first record with a name can have the base.
            var canHaveBase = !recordsWithBase.TryGetValue(errorRecord.Name, out var namesake) || IsSchemaOf(errorRecord, FindComponent(document, namesake));
            var reference = AddComponent(document, $"{errorRecord.Name}Data", errorRecord, canHaveBase ? new OpenApiSchema { AllOf = [baseReference, schema] } : schema);
            if (canHaveBase)
            {
                recordsWithBase[errorRecord.Name] = reference;
            }

            records[errorRecord.Name] = reference;
        }

        return records.Count > 1 && records.All(record => recordsWithBase[record.Key].Reference.Id == record.Value.Reference.Id)
            ? [CreateErrorDataMember(baseReference), new OpenApiSchema { OneOf = [.. records.Values.Select(CreateErrorDataMember)] }]
            : [CreateErrorDataMember(new OpenApiSchema { OneOf = [.. records.Values], Discriminator = CreateDiscriminator(records) })];
    }

    private static OpenApiSchema CreateErrorDataMember(IOpenApiSchema schema) => new()
    {
        Type = JsonSchemaType.Object,
        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal) { [ProblemMembers.ErrorData] = schema },
    };

    private static OpenApiSchema CreateBaseSchema() => new()
    {
        Type = JsonSchemaType.Object,
        Required = new HashSet<string>(StringComparer.Ordinal) { ProblemMembers.ErrorDataType },
        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            [ProblemMembers.ErrorDataType] = new OpenApiSchema { Type = JsonSchemaType.String },
        },
        Discriminator = CreateDiscriminator(new Dictionary<string, OpenApiSchemaReference>(StringComparer.Ordinal)),
    };

    private static OpenApiDiscriminator CreateDiscriminator(Dictionary<string, OpenApiSchemaReference> records) =>
        new() { PropertyName = ProblemMembers.ErrorDataType, Mapping = records };

    private OpenApiSchemaReference AddComponent(OpenApiDocument document, string name, Type owner, OpenApiSchema schema)
    {
        schema.Metadata = new Dictionary<string, object> { [ErrorRecordKey] = owner };

        // Two endpoints can each have a record with the same simple name, and a type of the application can have the name
        // of a record schema, so a taken name gets a number. Both checks are needed: the document does not have the types
        // of the later operations yet, and the reserved names miss the types that the application names itself.
        var number = 1;
        var componentName = name;
        while (!schemaNames.TryReserve(componentName, owner)
            || !document.AddComponent(componentName, schema) && !IsSchemaOf(owner, document.Components?.Schemas?[componentName]))
        {
            number++;
            componentName = $"{name}{number}";
        }

        return new OpenApiSchemaReference(componentName, document);
    }

    private static IOpenApiSchema? FindComponent(OpenApiDocument document, OpenApiSchemaReference reference) =>
        reference.Reference.Id is { } name ? document.Components?.Schemas?[name] : null;

    private static bool IsSchemaOf(Type errorRecord, IOpenApiSchema? schema) =>
        schema is OpenApiSchema { Metadata: { } metadata } && metadata.TryGetValue(ErrorRecordKey, out var owner) && errorRecord.Equals(owner);

    private static async Task<OpenApiSchema> CreateRecordSchemaAsync(
        Type errorRecord,
        OpenApiDocument document,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var options = context.ApplicationServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var recordSchema = await context.GetOrCreateSchemaAsync(errorRecord, parameterDescription: null, cancellationToken).ConfigureAwait(false);
        var inherited = ErrorData.InheritedPropertyNames(errorRecord, options).ToHashSet(StringComparer.Ordinal);

        // The copy of the record inside itself is not complete, so the component must be the whole schema.
        var record = new VisitedSchema(recordSchema, options.GetTypeInfo(errorRecord), Property: null);
        if (record.WithInnerSchemas().Skip(1).Any(inner => inner.TypeInfo.Type == errorRecord))
        {
            document.MoveToComponents(recordSchema);
        }

        var properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            [ProblemMembers.ErrorDataType] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [errorRecord.Name] },
        };
        foreach (var (name, property) in recordSchema.Properties ?? new Dictionary<string, IOpenApiSchema>())
        {
            if (!inherited.Contains(name))
            {
                properties[name] = document.MovePropertyToComponents(property);
            }
        }

        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = properties.Keys.Where(name => name == ProblemMembers.ErrorDataType || recordSchema.Required?.Contains(name) == true).ToHashSet(StringComparer.Ordinal),
            Properties = properties,
        };
    }
}
