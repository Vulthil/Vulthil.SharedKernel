namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// The generator cannot write a method for an endpoint. The message says why, as the end of a sentence.
/// </summary>
#pragma warning disable CA1064, S3871 // The exception never leaves the generator.
internal sealed class UnsupportedEndpointException(string reason) : Exception(reason);
#pragma warning restore CA1064, S3871
