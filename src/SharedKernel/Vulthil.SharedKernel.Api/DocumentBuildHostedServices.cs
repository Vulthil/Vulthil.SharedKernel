using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Chooses the hosted services that start when a build reads the OpenAPI document of the application
/// (<see cref="OpenApiDocumentBuild"/>).
/// </summary>
internal static class DocumentBuildHostedServices
{
    private const string WebServerTypeName = "Microsoft.AspNetCore.Hosting.GenericWebHostService";

    /// <summary>
    /// Makes the web server the only hosted service that the host starts, also when the application registers other hosted
    /// services later. The document needs the web server, because its start maps the endpoints.
    /// </summary>
    public static void StartOnlyTheWebServer(IServiceCollection services) =>
        // The host asks for all hosted services at once, and the container returns a registration of the whole list
        // instead of the services that are registered one by one.
        services.TryAddSingleton<IEnumerable<IHostedService>>(provider =>
        {
            var webServer = services.First(static service => service.ImplementationType?.FullName == WebServerTypeName);

            return [(IHostedService)ActivatorUtilities.CreateInstance(provider, webServer.ImplementationType!)];
        });
}
