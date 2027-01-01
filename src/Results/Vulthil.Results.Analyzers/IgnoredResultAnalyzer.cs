using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// Reports a statement that drops a result, or a task of one, before any code got its failure.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class IgnoredResultAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Diagnostics.IgnoredResult];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (OutcomeTypes.Of(start.Compilation) is { } types)
            {
                var handled = new HandledResults(types);
                start.RegisterOperationAction(statement => Analyze(statement, types, handled), OperationKind.ExpressionStatement);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, OutcomeTypes types, HandledResults handled)
    {
        var value = ((IExpressionStatementOperation)context.Operation).Operation;
        if (value is IAssignmentOperation ||
            types.OutcomeOf(value.Type) is null ||
            handled.AreSeen(value) ||
            IsInExpressionTree(value, types))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.IgnoredResult, value.Syntax.GetLocation(), value.Describe()));
    }

    // An expression tree describes a call and does not make it, and C# does not allow the assignment to '_' in it.
    private static bool IsInExpressionTree(IOperation value, OutcomeTypes types)
    {
        for (var parent = value.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation && types.IsExpressionTree(parent.Parent?.Type))
            {
                return true;
            }
        }

        return false;
    }
}
