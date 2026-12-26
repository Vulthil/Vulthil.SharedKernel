using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// The problem response of an operation that lists its errors in <typeparamref name="TError"/>. The response is the one
/// <see cref="CustomResults.Problem"/> creates for the error. The type documents itself for OpenAPI: an endpoint that
/// returns it gets one problem response for each status code that the errors in <typeparamref name="TError"/> map to,
/// and a <c>400</c> for a <see cref="ValidationError"/>, without <see cref="ProducesErrorsExtensions.ProducesErrors{TBuilder}"/>
/// or <see cref="ProducesErrorAttribute"/>.
/// </summary>
/// <remarks>
/// Every error record in <typeparamref name="TError"/> must declare its classification with an
/// <see cref="ErrorTypeAttribute"/>. An endpoint with an error record that does not declare it fails to build, so a
/// status code cannot be missing from the document without notice. When <typeparamref name="TError"/> is
/// <see cref="Error"/> itself, the errors are not known, so only the <c>400</c> is documented. The document also
/// describes the <c>errorData</c> of each error record that has a <see cref="PublicErrorAttribute"/>.
/// </remarks>
/// <typeparam name="TError">The type that lists the errors of the operation.</typeparam>
public sealed class ProblemHttpResult<TError> : IResult, IEndpointMetadataProvider, IStatusCodeHttpResult, IContentTypeHttpResult, IValueHttpResult, IValueHttpResult<ProblemDetails>
    where TError : notnull
{
    private readonly ProblemHttpResult _problem;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProblemHttpResult{TError}"/> class for the error of a failed
    /// <see cref="Outcome{TValue, TError}"/>.
    /// </summary>
    /// <param name="error">The error to answer with.</param>
    public ProblemHttpResult(Error error) => _problem = CustomResults.Problem(error);

    /// <summary>
    /// Gets the problem body.
    /// </summary>
    public ProblemDetails ProblemDetails => _problem.ProblemDetails;

    /// <summary>
    /// Gets the HTTP status code.
    /// </summary>
    public int StatusCode => _problem.StatusCode;

    /// <summary>
    /// Gets the content type of the response.
    /// </summary>
    public string ContentType => _problem.ContentType;

    int? IStatusCodeHttpResult.StatusCode => StatusCode;

    object? IValueHttpResult.Value => ProblemDetails;

    ProblemDetails? IValueHttpResult<ProblemDetails>.Value => ProblemDetails;

    /// <inheritdoc />
    public Task ExecuteAsync(HttpContext httpContext) => _problem.ExecuteAsync(httpContext);

    static void IEndpointMetadataProvider.PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Validation comes first so that it wins the shared 400: an outcome can always carry a validation error.
        var declarations = DeclaredErrorTypes.Of(typeof(TError))
            .Prepend(ErrorType.Validation)
            .Select(static errorType => new ProducesErrorAttribute(errorType))
            .DistinctBy(static declaration => declaration.StatusCode);

        foreach (var declaration in declarations)
        {
            // The MVC API explorer does not document a ProducesErrorAttribute that comes from endpoint metadata, so a
            // controller action needs the plain metadata type.
            builder.Metadata.Add(new ProducesResponseTypeMetadata(declaration.StatusCode, declaration.Type, [ProblemJsonContentType]));
        }

        foreach (var records in ErrorRecords.PublicOf(typeof(TError)).Values.GroupBy(static record => CustomResults.GetStatusCode(DeclaredErrorTypes.DeclaredBy(record))))
        {
            builder.Metadata.Add(new PublicErrorsMetadata(records.Key, [.. records]));
        }
    }

    internal const string ProblemJsonContentType = "application/problem+json";
}
