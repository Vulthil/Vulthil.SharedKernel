namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A property of a record.
/// </summary>
/// <param name="JsonName">The name in the JSON.</param>
/// <param name="Type">The type of the value.</param>
/// <param name="IsRequired">The JSON always has the member.</param>
/// <param name="Description">What the document says about the property.</param>
internal sealed record PropertyModel(string JsonName, CSharpType Type, bool IsRequired, string? Description);
