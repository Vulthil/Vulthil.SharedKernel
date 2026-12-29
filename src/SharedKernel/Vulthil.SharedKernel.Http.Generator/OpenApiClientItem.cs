using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// An <c>OpenApiClient</c> item of the project.
/// </summary>
/// <param name="Path">The path of the document.</param>
/// <param name="Name">The name of the service.</param>
/// <param name="Namespace">The namespace of the clients.</param>
/// <param name="Document">The text of the document.</param>
internal sealed record OpenApiClientItem(string Path, string Name, string Namespace, string Document)
{
    /// <summary>
    /// Reads the item from an additional file. The build files of the package give it the name and the namespace.
    /// </summary>
    /// <returns><see langword="null"/> for a file that is not an <c>OpenApiClient</c> item, and for a document that no
    /// build has written yet.</returns>
    public static OpenApiClientItem? Of(AdditionalText file, AnalyzerConfigOptionsProvider optionsProvider, CancellationToken cancellationToken)
    {
        var options = optionsProvider.GetOptions(file);
        if (!options.TryGetValue("build_metadata.AdditionalFiles.OpenApiClientName", out var name)
            || name.Length == 0
            || file.GetText(cancellationToken)?.ToString() is not { } document)
        {
            return null;
        }

        options.TryGetValue("build_metadata.AdditionalFiles.OpenApiClientNamespace", out var clientNamespace);

        return new OpenApiClientItem(file.Path, Identifiers.ToPascalCase(name), NamespaceOf(clientNamespace ?? name), document);
    }

    private static string NamespaceOf(string text) => string.Join(".", text.Split('.').Select(static part =>
    {
        var name = string.Concat(part.Select(static character => char.IsLetterOrDigit(character) ? character : '_'));

        return SyntaxFacts.IsValidIdentifier(name) ? Identifiers.Escape(name) : "_" + name;
    }));
}
