using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

internal static class OperationExtensions
{
    /// <summary>
    /// Gets the value before the conversions that the compiler added.
    /// </summary>
    public static IOperation WithoutConversion(this IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } conversion)
        {
            value = conversion.Operand;
        }

        return value;
    }

    /// <summary>
    /// Gets the call or the variable that an <c>await</c>, a <c>ConfigureAwait</c> or a <c>GetResult</c> takes the value from.
    /// </summary>
    public static IOperation WithoutAwaiting(this IOperation value) => value.WithoutConversion() switch
    {
        IAwaitOperation awaited => awaited.Operation.WithoutAwaiting(),
        IInvocationOperation { Instance: { } task } when IsPartOfAwaiting(task.Type) => task.WithoutAwaiting(),
        var other => other,
    };

    public static bool IsTargetOfAssignment(this IOperation value) => value.Parent is IAssignmentOperation assignment && assignment.Target == value;

    /// <summary>
    /// Gets the name of the call or the variable that gives the value, for a message.
    /// </summary>
    public static string Describe(this IOperation value) => value.WithoutAwaiting() switch
    {
        IConditionalAccessOperation access => access.WhenNotNull.Describe(),
        IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke, Instance: { } function and not IConditionalAccessInstanceOperation } => function.Describe(),
        IInvocationOperation call => call.TargetMethod.Name,
        IMemberReferenceOperation reference => reference.Member.Name,
        ILocalReferenceOperation reference => reference.Local.Name,
        IParameterReferenceOperation reference => reference.Parameter.Name,
        var other => other.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? other.Syntax.ToString(),
    };

    private static bool IsPartOfAwaiting(ITypeSymbol? type) =>
        type?.ContainingNamespace?.ToDisplayString() is "System.Threading.Tasks" or "System.Runtime.CompilerServices";
}
