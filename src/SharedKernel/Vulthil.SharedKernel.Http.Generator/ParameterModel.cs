namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A parameter of a client method.
/// </summary>
/// <param name="Name">The name in the request.</param>
/// <param name="Identifier">The name in the method.</param>
/// <param name="Location">The part of the request that has the value.</param>
/// <param name="Type">The type of the value.</param>
/// <param name="IsRequired">The caller must give a value.</param>
internal sealed record ParameterModel(string Name, string Identifier, ParameterLocation Location, CSharpType Type, bool IsRequired);
