namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// An enum of the client, for a schema that lists texts.
/// </summary>
internal sealed record EnumModel(string Name, string? Description, IReadOnlyList<string> Values);
