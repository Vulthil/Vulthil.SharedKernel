namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Tells startup code if it runs in a build that writes the OpenAPI document of the application.
/// </summary>
/// <remarks>
/// <para>
/// A project that sets the MSBuild property <c>OpenApiGenerateDocuments</c> to <c>true</c> starts its application in the
/// build to read the document. The code in <c>Program.cs</c> runs too, on a machine that can lack the systems that the
/// application connects to. Skip such work in the build:
/// </para>
/// <code>
/// if (!OpenApiDocumentBuild.IsRunning)
/// {
///     await LoadSettingsFromAnotherServiceAsync();
/// }
/// </code>
/// <para>
/// Hosted services, <c>ValidateOnStart</c>, <c>MigrateAsync</c>, and <c>EnsureCreatedAsync</c> need no check, because the
/// packages keep them off in the build. Register all services as usual: a parameter of an endpoint whose type is not
/// registered counts as the request body.
/// </para>
/// </remarks>
public static class OpenApiDocumentBuild
{
    /// <summary>
    /// Gets a value indicating whether a build runs the application to read its OpenAPI document.
    /// </summary>
    /// <value><see langword="true"/> in such a build; <see langword="false"/> in a normal run.</value>
    public static bool IsRunning => OpenApiDocumentTool.IsRunning;
}
