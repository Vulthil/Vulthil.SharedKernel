using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Describes the logins of the application in the components of the document, and refers to them from each operation that
/// needs a login.
/// </summary>
internal sealed class SecuritySchemesTransformer : IOpenApiOperationTransformer, IOpenApiDocumentTransformer
{
    private readonly List<(string Name, Func<IServiceProvider, OpenApiSecurityScheme> CreateScheme)> _logins = [];

    public void Add(string name, Func<IServiceProvider, OpenApiSecurityScheme> createScheme) => _logins.Add((name, createScheme));

    /// <inheritdoc />
    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var authorization = await OperationAuthorization.FindAsync(context.Description.ActionDescriptor, context.ApplicationServices).ConfigureAwait(false);
        if (!authorization.NeedsLogin)
        {
            return;
        }

        operation.Security ??= [];
        foreach (var name in await FindAcceptedLoginsAsync(authorization, context.ApplicationServices).ConfigureAwait(false))
        {
            // Each requirement in the list is a choice of its own. Two logins in one requirement would both be needed.
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(name, context.Document)] = [],
            });
        }
    }

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var (name, createScheme) in _logins)
        {
            if (!document.AddComponent(name, createScheme(context.ApplicationServices)))
            {
                throw new InvalidOperationException($"The OpenAPI document already has a login with the name '{name}'. Give each login its own name.");
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Finds the logins that the operation accepts. A login is known by the name of its authentication scheme. When the
    /// accepted schemes have no login with their name, every login can be the right one.
    /// </summary>
    private async Task<IReadOnlyList<string>> FindAcceptedLoginsAsync(OperationAuthorization authorization, IServiceProvider services)
    {
        var names = _logins.Select(static login => login.Name).ToArray();
        var accepted = authorization.Schemes.Count > 0
            ? Array.FindAll(names, name => authorization.Schemes.Contains(name, StringComparer.OrdinalIgnoreCase))
            : await FindLoginsOfDefaultSchemeAsync(names, services).ConfigureAwait(false);

        return accepted.Length > 0 ? accepted : names;
    }

    /// <summary>
    /// Leaves out the logins of the other schemes. A login with the name of no scheme stays, because it can be another way to
    /// log in to the default scheme.
    /// </summary>
    private static async Task<string[]> FindLoginsOfDefaultSchemeAsync(string[] names, IServiceProvider services)
    {
        if (services.GetService<IAuthenticationSchemeProvider>() is not { } provider
            || await provider.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false) is not { } defaultScheme
            || !names.Contains(defaultScheme.Name, StringComparer.OrdinalIgnoreCase))
        {
            return names;
        }

        var otherSchemes = (await provider.GetAllSchemesAsync().ConfigureAwait(false))
            .Select(static scheme => scheme.Name)
            .Where(name => name != defaultScheme.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Array.FindAll(names, name => !otherSchemes.Contains(name));
    }
}
