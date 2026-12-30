using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the null, the default value and the deprecation of a property at the property. All places that use a type
/// share its component schema, so such a fact in the component would count for each of them.
/// </summary>
/// <remarks>
/// ASP.NET Core finds the null of a property with a type of its own by the setter. A property without a setter on ASP.NET
/// Core 10, such as <c>Money? Total { get; }</c>, and a field then look as if they are never null. On ASP.NET Core 10, a
/// text without a setter looks as if it can be null.
/// </remarks>
internal sealed class PropertyFactsSchemaTransformer : IOpenApiSchemaTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var visited in VisitedSchema.Of(schema, context))
        {
            if (visited.Property is { } property)
            {
                DescribeNull(visited, property);
                MoveFactsOutOfComponent(visited);
            }
        }

        return Task.CompletedTask;
    }

    private static void DescribeNull(VisitedSchema visited, JsonPropertyInfo property)
    {
        if (CanReturnNull(property) && !AllowsAnyValue(visited))
        {
            visited.Schema.MarkNullableProperty();
        }
#if !NET11_0_OR_GREATER
        else if (IsNeverNullWithoutSetter(property))
        {
            visited.Schema.Type &= ~JsonSchemaType.Null;
        }
#endif
    }

    private static void MoveFactsOutOfComponent(VisitedSchema visited)
    {
        var schema = visited.Schema;
        if (!schema.HasComponentName())
        {
            return;
        }

        if (schema.Default is { } defaultValue)
        {
            schema.MarkPropertyDefault(defaultValue);
            schema.Default = null;
        }

        // ASP.NET Core 11 marks the reference of an obsolete property itself, but the schema has the mark too.
        schema.Deprecated &= visited.ValueTypeInfo.Type.IsDefined(typeof(ObsoleteAttribute), inherit: false);
    }

    // Null is a value of such a type already, and a choice permits only one match.
    private static bool AllowsAnyValue(VisitedSchema visited) =>
        visited is { ValueTypeInfo.Kind: JsonTypeInfoKind.None, Schema: { Type: null, Enum: null } };

    private static bool CanReturnNull(JsonPropertyInfo property) =>
        property.IsGetNullable && (Nullable.GetUnderlyingType(property.PropertyType) is not null || ReadStateOf(property) == NullabilityState.Nullable);

    private static NullabilityState ReadStateOf(JsonPropertyInfo property) => property.AttributeProvider switch
    {
        PropertyInfo member => new NullabilityInfoContext().Create(member).ReadState,
        FieldInfo field => new NullabilityInfoContext().Create(field).ReadState,
        _ => NullabilityState.Unknown,
    };

#if !NET11_0_OR_GREATER
    // The parameter of a constructor can set such a property, and then the null of the parameter counts for a request.
    private static bool IsNeverNullWithoutSetter(JsonPropertyInfo property) =>
        property is { Set: null, IsGetNullable: false, AssociatedParameter: null };
#endif
}
