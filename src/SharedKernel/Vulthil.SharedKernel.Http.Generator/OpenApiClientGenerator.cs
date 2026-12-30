using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Writes the clients for each <c>OpenApiClient</c> item of a project.
/// </summary>
[Generator(LanguageNames.CSharp)]
internal sealed class OpenApiClientGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var items = context.AdditionalTextsProvider
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (file, cancellationToken) => OpenApiClientItem.Of(file.Left, file.Right, cancellationToken))
            .Where(static item => item is not null);
        var features = context.CompilationProvider.Select(static (compilation, _) => LanguageFeatures.Of(compilation));

        context.RegisterSourceOutput(items.Combine(features), static (output, input) => Generate(output, input.Left!, input.Right));
    }

    private static void Generate(SourceProductionContext output, OpenApiClientItem item, LanguageFeatures features)
    {
        OpenApiDocument document;
        try
        {
            document = OpenApiDocument.Read(item.Document);
        }
        catch (FormatException exception)
        {
            Report(Diagnostics.UnreadableDocument, item.Path, exception.Message);
            return;
        }

        var typeNames = new Identifiers([.. ClientFileWriter.HelperNames, item.Name + "ClientsExtensions"]);
        var types = new TypeCatalog(document, typeNames, (value, reason) => Report(Diagnostics.UntypedValue, item.Name, value, reason));
        var reader = new ClientReader(
            document,
            item.Name,
            typeNames,
            types,
            (endpoint, reason) => Report(Diagnostics.UnsupportedEndpoint, item.Name, endpoint, reason),
            endpoint => Report(Diagnostics.FileAnswer, item.Name, endpoint));
        var clients = reader.Read();
        var cases = new CaseCompleter((value, reason) => Report(Diagnostics.UntypedValue, item.Name, value, reason));
        foreach (var record in types.Records)
        {
            cases.Complete(record);
        }

        output.AddSource($"{item.Namespace.Replace("@", "")}.{item.Name}Clients.g.cs", new ClientFileWriter(item, features).Write(clients, types));

        void Report(DiagnosticDescriptor descriptor, params object[] arguments) =>
            output.ReportDiagnostic(Diagnostic.Create(descriptor, Location.Create(item.Path, new TextSpan(), new LinePositionSpan()), arguments));
    }
}
