using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// The types of a compilation that the analyzer needs to know.
/// </summary>
internal sealed class OutcomeTypes
{
    private readonly Compilation _compilation;
    private readonly INamedTypeSymbol _outcome;
    private readonly ISymbol? _valueOfResult;
    private readonly INamedTypeSymbol? _expressionTree;
    private readonly ImmutableArray<INamedTypeSymbol?> _tasks;

    private OutcomeTypes(Compilation compilation, INamedTypeSymbol outcome)
    {
        _compilation = compilation;
        _outcome = outcome;
        _valueOfResult = compilation.GetTypeByMetadataName("Vulthil.Results.Result`1")?.GetMembers("Value").SingleOrDefault();
        _expressionTree = compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
        _tasks =
        [
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
            compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1"),
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1"),
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1"),
        ];
    }

    /// <summary>
    /// Finds the types, or returns <see langword="null"/> when the compilation does not know <c>IOutcome</c>.
    /// </summary>
    public static OutcomeTypes? Of(Compilation compilation) =>
        compilation.GetTypeByMetadataName("Vulthil.Results.IOutcome") is { } outcome ? new OutcomeTypes(compilation, outcome) : null;

    /// <summary>
    /// Gets the outcome type that <paramref name="type"/> is, or that a task of this type gives.
    /// </summary>
    public ITypeSymbol? OutcomeOf(ITypeSymbol? type)
    {
        var value = IsTask(type) ? ((INamedTypeSymbol)type!).TypeArguments[0] : type;

        // Everything converts to and from dynamic, so the conversion says nothing about it.
        return value is not null and not IDynamicTypeSymbol && _compilation.ClassifyCommonConversion(value, _outcome).IsImplicit ? value : null;
    }

    public bool IsTask(ITypeSymbol? type) =>
        type is INamedTypeSymbol { IsGenericType: true } && _tasks.Contains(type.OriginalDefinition, SymbolEqualityComparer.Default);

    public bool IsValueOfResult(IPropertySymbol property) => AreSame(property.OriginalDefinition, _valueOfResult);

    public bool IsExpressionTree(ITypeSymbol? type) => type is not null && AreSame(type.OriginalDefinition, _expressionTree);

    /// <summary>
    /// Finds out if <paramref name="method"/> is one of the methods of the <c>Vulthil.Results</c> package.
    /// </summary>
    public bool IsOfThePackage(IMethodSymbol method) => AreSame(method.ContainingAssembly, _outcome.ContainingAssembly);

    public static bool AreSame(ISymbol? left, ISymbol? right) => left is not null && SymbolEqualityComparer.Default.Equals(left, right);
}
