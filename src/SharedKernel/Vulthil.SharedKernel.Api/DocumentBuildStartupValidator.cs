using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Accepts all options when a build reads the OpenAPI document of the application (<see cref="OpenApiDocumentTool"/>). A
/// build does not have the settings of the application, so the options with <c>ValidateOnStart</c> would stop the host.
/// </summary>
// IStartupValidator is obsolete on .NET 11, but only a service with this interface, and without the asynchronous one, makes
// the host skip the validators of both interfaces.
#pragma warning disable SYSLIB0066
internal sealed class DocumentBuildStartupValidator : IStartupValidator
{
    /// <summary>
    /// Makes this the validator of the host, also when the application registers options with <c>ValidateOnStart</c> later.
    /// </summary>
    public static void Register(IServiceCollection services) =>
        services.AddSingleton<IStartupValidator, DocumentBuildStartupValidator>();

    /// <inheritdoc />
    public void Validate()
    {
    }
}
