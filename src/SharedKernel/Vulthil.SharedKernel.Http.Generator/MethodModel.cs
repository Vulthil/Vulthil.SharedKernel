namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// The method of a client for one endpoint.
/// </summary>
/// <param name="Name">The name of the method, without <c>Async</c>.</param>
/// <param name="Endpoint">The endpoint.</param>
/// <param name="Parameters">The parameters, with the required ones first.</param>
/// <param name="Value">The type of the body of a successful answer, or <see langword="null"/> when it has no body.</param>
/// <param name="Errors">The public errors that the endpoint documents.</param>
internal sealed record MethodModel(
    string Name,
    Endpoint Endpoint,
    IReadOnlyList<ParameterModel> Parameters,
    CSharpType? Value,
    IReadOnlyList<ErrorCaseModel> Errors)
{
    /// <summary>
    /// The name of the record for the errors of the method, when it has <see cref="Errors"/>.
    /// </summary>
    public string? ErrorTypeName { get; init; }
}
