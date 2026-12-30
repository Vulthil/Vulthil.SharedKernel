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
                var failures = new SeenFailures(types);
                start.RegisterOperationAction(statement => Analyze(statement, types, failures), OperationKind.ExpressionStatement);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, OutcomeTypes types, SeenFailures failures)
    {
        var value = ((IExpressionStatementOperation)context.Operation).Operation;
        if (value is IAssignmentOperation ||
            types.OutcomeOf(value.Type) is null ||
            failures.Include(value) ||
            IsInExpressionTree(value, types))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.IgnoredResult, value.Syntax.GetLocation(), NameOf(value)));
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

    private static string NameOf(IOperation value) => value switch
    {
        IAwaitOperation awaited => NameOf(awaited.Operation),
        IConditionalAccessOperation access => NameOf(access.WhenNotNull),
        IInvocationOperation { Instance: { } task } when IsPartOfAwaiting(task.Type) => NameOf(task),
        IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke, Instance: { } function and not IConditionalAccessInstanceOperation } => NameOf(function),
        IInvocationOperation call => call.TargetMethod.Name,
        IMemberReferenceOperation reference => reference.Member.Name,
        ILocalReferenceOperation reference => reference.Local.Name,
        IParameterReferenceOperation reference => reference.Parameter.Name,
        _ => value.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? value.Syntax.ToString(),
    };

    // A task and its awaiters have methods such as ConfigureAwait and GetResult, which say nothing about the call.
    private static bool IsPartOfAwaiting(ITypeSymbol? type) =>
        type?.ContainingNamespace?.ToDisplayString() is "System.Threading.Tasks" or "System.Runtime.CompilerServices";
}
