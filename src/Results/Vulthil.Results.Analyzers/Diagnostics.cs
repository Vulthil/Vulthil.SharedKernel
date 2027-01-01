using Microsoft.CodeAnalysis;

namespace Vulthil.Results.Analyzers;

internal static class Diagnostics
{
    private const string Category = "Usage";
    private const string HelpLink = "https://vulthil.github.io/Vulthil.SharedKernel/articles/result-pattern.html#ignored-results";

    public static readonly DiagnosticDescriptor IgnoredResult = new(
        "VRES001",
        "A result is ignored",
        "The result of '{0}' is ignored, so a failure is lost. Handle the result or return it. To ignore it on purpose, assign it to '_'.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLink);

    public static readonly DiagnosticDescriptor UnreadResult = new(
        "VRES002",
        "A variable with a result is never read",
        "No code reads the result in '{0}', so a failure is lost. Handle the result or return it. To ignore it on purpose, assign it to '_'.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLink);

    public static readonly DiagnosticDescriptor UncheckedValue = new(
        "VRES003",
        "The value of a result is read without a check",
        "The value of '{0}' is read without a check, and a failure throws an exception here. Check 'IsSuccess' first, or use 'Match', 'Map' or 'Bind'.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLink);
}
