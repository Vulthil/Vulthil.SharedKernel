namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A client class, with one method for each endpoint of one tag.
/// </summary>
internal sealed record ClientModel(string Name, IReadOnlyList<MethodModel> Methods);
