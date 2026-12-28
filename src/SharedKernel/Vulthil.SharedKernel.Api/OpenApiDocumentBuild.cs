using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// The run of an application in which a build reads its OpenAPI document. The tool of the package
/// <c>Microsoft.Extensions.ApiDescription.Server</c> loads the application and starts its host, on a machine that has no
/// message broker and no database.
/// </summary>
internal static class OpenApiDocumentBuild
{
    private const string DocumentToolAssemblyName = "GetDocument.Insider";
    private const string WebServerTypeName = "Microsoft.AspNetCore.Hosting.GenericWebHostService";

    public static bool IsRunning => Assembly.GetEntryAssembly()?.GetName().Name == DocumentToolAssemblyName;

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
