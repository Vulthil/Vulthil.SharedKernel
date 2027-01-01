using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Extension methods that describe the logins of an application in its OpenAPI document.
/// </summary>
public static class SecuritySchemeExtensions
{
    private static readonly ConditionalWeakTable<OpenApiOptions, SecuritySchemesTransformer> _transformers = [];

    /// <summary>
    /// Describes a login (a security scheme) in the OpenAPI document, and refers to it from each operation that needs a login.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An operation needs a login when ASP.NET Core checks one for its requests: it has <c>[Authorize]</c>,
    /// <c>RequireAuthorization()</c>, an attribute with authorization requirements or an MVC <c>AuthorizeFilter</c>, or it has
    /// nothing and the application has a <c>FallbackPolicy</c>. <c>[AllowAnonymous]</c> wins. A policy that lets everyone in
    /// counts too, because only a request can tell the result of a policy.
    /// </para>
    /// <para>
    /// Call the method again for another login, and give each login the name of its authentication scheme. An operation then
    /// refers only to the logins of the schemes that it accepts: the schemes of its policies, or else the default scheme. It
    /// refers to all logins when none of them has the name of an accepted scheme.
    /// </para>
    /// <para>
    /// The method only describes the login, and registers no authentication. The <c>401</c> and <c>403</c> answers of the
    /// operations are in each document of <c>AddOpenApiServices</c>, also without this method.
    /// </para>
    /// <para>
    /// <paramref name="createScheme"/> also runs in a build that writes the document. A build can lack the settings of the
    /// application, and when the function throws, the build stops. Use <see cref="OpenApiDocumentBuild.IsRunning"/> to
    /// give the build a value of its own.
    /// </para>
    /// </remarks>
    /// <param name="options">The options of the document.</param>
    /// <param name="name">
    /// The name of the login in the document, such as <c>Bearer</c>. Each login needs its own name. Upper and lower case do not
    /// matter when it is compared with the name of an authentication scheme.
    /// </param>
    /// <param name="createScheme">
    /// Makes the description of the login. It gets the services of the application, and it runs for each document that is made.
    /// </param>
    /// <returns>The options for chaining.</returns>
    public static OpenApiOptions AddSecurityScheme(this OpenApiOptions options, string name, Func<IServiceProvider, OpenApiSecurityScheme> createScheme)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(createScheme);

        // All logins of a document share one transformer, because an operation with several logins needs to know all of them.
        if (!_transformers.TryGetValue(options, out var transformer))
        {
            transformer = new SecuritySchemesTransformer();
            options.AddOperationTransformer(transformer).AddDocumentTransformer(transformer);
            _transformers.Add(options, transformer);
        }

        transformer.Add(name, createScheme);

        return options;
    }
}
