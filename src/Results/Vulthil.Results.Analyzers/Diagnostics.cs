using Microsoft.CodeAnalysis;

namespace Vulthil.Results.Analyzers;

internal static class Diagnostics
{
    public static readonly DiagnosticDescriptor IgnoredResult = new(
        "VRES001",
        "A result is ignored",
        "The result of '{0}' is ignored, so a failure is lost. Handle the result or return it. To ignore it on purpose, assign it to '_'.",
        "Usage",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: "https://vulthil.github.io/Vulthil.SharedKernel/articles/result-pattern.html#ignored-results");
}
