namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A property of a record.
/// </summary>
/// <param name="JsonName">The name in the JSON.</param>
/// <param name="Schema">The schema of the value.</param>
/// <param name="Type">The type of the value.</param>
/// <param name="IsRequired">The JSON always has the member.</param>
/// <param name="Description">What the document says about the property.</param>
internal sealed record PropertyModel(string JsonName, JsonNode Schema, CSharpType Type, bool IsRequired, string? Description)
{
    // The base record has a property for the same member, but the JSON of this record needs another one.
    public bool Redefines { get; init; }

    // A service can leave out a member that is null, so only a member that is never null is required in C#.
    public bool IsMandatory => IsRequired && !Type.IsNullable;

    // The JSON has the member with null when the property has no value.
    public bool WritesNull => IsRequired && Type.IsNullable;

    // A schema without a name gives each place that has it another type, so the content of the schemas counts too.
    public bool HasTypeOf(PropertyModel other) => Type.Name == other.Type.Name || Schema.HasContentOf(other.Schema);
}
