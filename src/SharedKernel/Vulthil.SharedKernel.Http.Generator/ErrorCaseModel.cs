namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A public error record that an endpoint documents.
/// </summary>
internal sealed record ErrorCaseModel(string Name, IReadOnlyList<PropertyModel> Properties, bool HasAdditionalProperties);
