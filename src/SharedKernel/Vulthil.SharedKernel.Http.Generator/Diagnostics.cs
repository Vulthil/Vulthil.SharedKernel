using Microsoft.CodeAnalysis;

namespace Vulthil.SharedKernel.Http.Generator;

internal static class Diagnostics
{
    private const string Category = "OpenApiClient";

    public static readonly DiagnosticDescriptor UnreadableDocument = new(
        "VSKHTTP001",
        "The OpenAPI document cannot be read",
        "Cannot read the OpenAPI document '{0}': {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedEndpoint = new(
        "VSKHTTP002",
        "The client has no method for an endpoint",
        "The {0} client has no method for '{1}', because {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UntypedValue = new(
        "VSKHTTP003",
        "A value has no type of its own",
        "The {0} client cannot describe '{1}' completely, because {2}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor FileAnswer = new(
        "VSKHTTP004",
        "A method does not return the file of its endpoint",
        "The {0} client method for '{1}' does not return the file that the endpoint answers with. A partial class of the client can have your own method that reads it.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
