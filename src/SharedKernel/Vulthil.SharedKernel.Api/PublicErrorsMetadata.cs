namespace Vulthil.SharedKernel.Api;

/// <summary>
/// The public error records that an endpoint can answer with one status code. <see cref="ProblemHttpResult{TError}"/> adds
/// it to its endpoint, and <see cref="PublicErrorsOperationTransformer"/> documents the records.
/// </summary>
/// <param name="StatusCode">The HTTP status code that the records map to.</param>
/// <param name="ErrorRecords">The error records.</param>
internal sealed record PublicErrorsMetadata(int StatusCode, IReadOnlyList<Type> ErrorRecords);
