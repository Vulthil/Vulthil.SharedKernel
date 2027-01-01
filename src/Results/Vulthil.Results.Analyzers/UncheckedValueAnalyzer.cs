using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// Reports a read of <c>Result&lt;T&gt;.Value</c>, which throws for a failure, when the code around it got the result from
/// a call and uses it for nothing else, so nobody can have checked it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class UncheckedValueAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Diagnostics.UncheckedValue];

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
        var reads = new List<(IPropertyReferenceOperation Read, IOperation Result)>();
        var readResults = new HashSet<IOperation>();
        var uncheckedLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var usedLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        // An operation comes before its parts, so a read of the value comes before the result it reads.
        foreach (var operation in context.OperationBlocks.SelectMany(static block => block.DescendantsAndSelf()))
        {
            switch (operation)
            {
                case IPropertyReferenceOperation { Instance: { } instance } read when types.IsValueOfResult(read.Property):
                    var result = instance.WithoutAwaiting();
                    reads.Add((read, result));
                    readResults.Add(result);
                    break;
                case IVariableDeclaratorOperation declarator when IsUncheckedCall(declarator.GetVariableInitializer()?.Value.WithoutAwaiting()):
                    uncheckedLocals.Add(declarator.Symbol);
                    break;
                case ILocalReferenceOperation { Parent: IAssignmentOperation assignment } target when target.IsTargetOfAssignment():
                    if (IsUncheckedCall(assignment.Value.WithoutAwaiting()))
                    {
                        uncheckedLocals.Add(target.Local);
                    }

                    break;
                case ILocalReferenceOperation local when !readResults.Contains(local):
                    usedLocals.Add(local.Local);
                    break;
            }
        }

        foreach (var (read, result) in reads.Where(read => IsUncheckedLocal(read.Result) || IsUncheckedCall(read.Result)))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.UncheckedValue, read.Syntax.GetLocation(), result.Describe()));
        }

        bool IsUncheckedLocal(IOperation result) =>
            result is ILocalReferenceOperation { Local: var local } && uncheckedLocals.Contains(local) && !usedLocals.Contains(local);

        // A method that returns a plain value cannot fail: the compiler makes the result from the value. A method that
        // returns any type, such as 'First', only picks a result, and other code can have checked it.
        bool IsUncheckedCall(IOperation? result) =>
            result is IInvocationOperation { TargetMethod.OriginalDefinition.ReturnType: not ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } } call &&
            types.OutcomeOf(call.Type) is not null &&
            !handled.AreChecked(call);
    }
}
