using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// The rules that an operation has for a login. They come from the same policies as in the authorization middleware of
/// ASP.NET Core and in the <see cref="AuthorizeFilter"/> of MVC, which decide about a request.
/// </summary>
/// <param name="NeedsLogin">A request without a login is refused (<c>401</c>).</param>
/// <param name="CanRefuseUser">A request with a login can be refused too (<c>403</c>).</param>
/// <param name="Schemes">The authentication schemes that the policies name. Without one, the default scheme applies.</param>
internal sealed record OperationAuthorization(bool NeedsLogin, bool CanRefuseUser, IReadOnlyList<string> Schemes)
{
    private static readonly OperationAuthorization _open = new(NeedsLogin: false, CanRefuseUser: false, []);
    private static readonly OperationAuthorization _unknownPolicy = new(NeedsLogin: true, CanRefuseUser: true, []);
    private static readonly DefaultAuthorizationPolicyProvider _policiesWithoutServices = new(Options.Create(new AuthorizationOptions()));

    /// <summary>
    /// Gets the reason why the policies of the operation are not known.
    /// </summary>
    public string? Failure { get; private init; }

    public static async Task<OperationAuthorization> FindAsync(ActionDescriptor action, IServiceProvider services)
    {
        var strictest = _open;
        foreach (var metadata in FindMetadata(action, services))
        {
            var authorization = await EvaluateAsync(metadata, services).ConfigureAwait(false);
            if (Strictness(authorization) >= Strictness(strictest))
            {
                strictest = authorization;
            }
        }

        return strictest;
    }

    private static int Strictness(OperationAuthorization authorization) =>
        (authorization.NeedsLogin ? 1 : 0) + (authorization.CanRefuseUser ? 1 : 0);

    /// <summary>
    /// What <c>MapControllers()</c> and its route group add, such as <c>RequireAuthorization()</c>, is only in the endpoint of
    /// an action. An action has several endpoints when the application maps the controllers in several groups. The document has
    /// one operation for them, so the endpoint with the route of the operation counts, or else all of them.
    /// </summary>
    private static IReadOnlyList<EndpointMetadataCollection> FindMetadata(ActionDescriptor action, IServiceProvider services)
    {
        var endpoints = action is ControllerActionDescriptor
            ? (services.GetService<EndpointDataSource>()?.Endpoints ?? [])
                .OfType<RouteEndpoint>()
                .Where(endpoint => endpoint.Metadata.GetMetadata<ActionDescriptor>() == action)
                .ToArray()
            : [];
        if (endpoints.Length == 0)
        {
            return [new EndpointMetadataCollection(action.EndpointMetadata)];
        }

        var route = action.AttributeRouteInfo?.Template?.Trim('/');
        var endpointOfRoute = Array.Find(endpoints, endpoint => string.Equals(endpoint.RoutePattern.RawText?.Trim('/'), route, StringComparison.OrdinalIgnoreCase));

        return endpointOfRoute is null ? [.. endpoints.Select(static endpoint => endpoint.Metadata)] : [endpointOfRoute.Metadata];
    }

    private static async Task<OperationAuthorization> EvaluateAsync(EndpointMetadataCollection metadata, IServiceProvider services)
    {
        if (metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return _open;
        }

        var filters = metadata.GetMetadata<IAllowAnonymousFilter>() is null ? metadata.GetOrderedMetadata<AuthorizeFilter>() : [];
        try
        {
            var policies = await CombinePoliciesAsync(metadata, filters, services).ConfigureAwait(false);
            var requirements = policies.SelectMany(static policy => policy.Requirements)
                .Concat(metadata.GetOrderedMetadata<IAuthorizationRequirementData>().SelectMany(static data => data.GetRequirements()))
                .ToArray();

            return new OperationAuthorization(
                requirements.Length > 0,
                requirements.Any(static requirement => requirement is not DenyAnonymousAuthorizationRequirement),
                [.. policies.SelectMany(static policy => policy.AuthenticationSchemes)]);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A policy that does not exist, or a policy provider without its settings in a build, must not take away the document.
            return (filters.Count > 0 || metadata.Any(IsAuthorization) ? _unknownPolicy : _open) with { Failure = exception.Message };
        }
    }

    private static async Task<IReadOnlyList<AuthorizationPolicy>> CombinePoliciesAsync(
        EndpointMetadataCollection metadata,
        IReadOnlyList<AuthorizeFilter> filters,
        IServiceProvider services)
    {
        var provider = services.GetService<IAuthorizationPolicyProvider>() ?? _policiesWithoutServices;
        var policies = new List<AuthorizationPolicy?>
        {
            await AuthorizationPolicy.CombineAsync(
                provider,
                metadata.GetOrderedMetadata<IAuthorizeData>(),
                metadata.GetOrderedMetadata<AuthorizationPolicy>()).ConfigureAwait(false),
        };
        foreach (var filter in filters)
        {
            policies.Add(filter.Policy ?? await AuthorizationPolicy.CombineAsync(filter.PolicyProvider ?? provider, filter.AuthorizeData ?? []).ConfigureAwait(false));
        }

        return [.. policies.OfType<AuthorizationPolicy>()];
    }

    private static bool IsAuthorization(object metadata) =>
        metadata is IAuthorizeData or AuthorizationPolicy or IAuthorizationRequirementData;
}
