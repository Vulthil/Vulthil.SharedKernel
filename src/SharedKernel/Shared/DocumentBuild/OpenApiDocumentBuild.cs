using System.Reflection;

namespace Vulthil.SharedKernel;

/// <summary>
/// Tells if a build runs the application to read its OpenAPI document. The tool of the package
/// <c>Microsoft.Extensions.ApiDescription.Server</c> loads the application and starts its host, on a machine that has no
/// message broker, no database, and no connection strings. Each package that would connect in that run compiles this file.
/// </summary>
internal static class OpenApiDocumentBuild
{
    private const string DocumentToolAssemblyName = "GetDocument.Insider";

    public static bool IsRunning => Assembly.GetEntryAssembly()?.GetName().Name == DocumentToolAssemblyName;
}
