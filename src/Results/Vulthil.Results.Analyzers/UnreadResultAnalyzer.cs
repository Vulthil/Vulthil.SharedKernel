using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// Reports a variable that gets a result, or a task of one, when no code reads the variable.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class UnreadResultAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Diagnostics.UnreadResult];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (OutcomeTypes.Of(start.Compilation) is { } types)
            {
                var handled = new HandledResults(types);
                start.RegisterOperationBlockAction(member => Analyze(member, types, handled));
            }
        });
    }

    private static void Analyze(OperationBlockAnalysisContext context, OutcomeTypes types, HandledResults handled)
    {
        var read = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var assigned = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in context.OperationBlocks.SelectMany(static block => block.DescendantsAndSelf()))
        {
            switch (operation)
            {
                case IVariableDeclaratorOperation declarator when CanLoseFailure(declarator.GetVariableInitializer()?.Value):
                    assigned.Add(declarator.Symbol);
                    break;
                case ILocalReferenceOperation { Parent: IAssignmentOperation { Parent: IExpressionStatementOperation } assignment } target when target.IsTargetOfAssignment():
                    if (CanLoseFailure(assignment.Value))
                    {
                        assigned.Add(target.Local);
                    }

                    break;
                case ILocalReferenceOperation reference:
                    read.Add(reference.Local);
                    break;
            }
        }

        foreach (var local in assigned.Where(local => !read.Contains(local) && !IsNamedLikeDiscard(local)))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.UnreadResult, local.Locations[0], local.Name));
        }

        bool CanLoseFailure(IOperation? value) =>
            value is not null && types.OutcomeOf(value.WithoutConversion().Type) is not null && !handled.AreSeen(value);
    }

    // 'var _ = ...' declares a variable with the name '_', but the code means a discard.
    private static bool IsNamedLikeDiscard(ILocalSymbol local) => local.Name.All(static character => character == '_');
}
