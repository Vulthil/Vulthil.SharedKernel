using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// Finds the values whose failure some code already got, for example the function of <c>TapError</c>. Dropping such a
/// value loses nothing.
/// </summary>
internal sealed class SeenFailures(OutcomeTypes types)
{
    public bool Include(IOperation? value) => value switch
    {
        IAwaitOperation awaited => Include(awaited.Operation),
        IConversionOperation conversion => Include(conversion.Operand),
        IConditionalAccessOperation access => Include(access.WhenNotNull),
        IInvocationOperation call => IncludeResultOf(call),
        _ => false,
    };

    private bool IncludeResultOf(IInvocationOperation call)
    {
        var method = call.TargetMethod;
        if (types.IsOfThePackage(method))
        {
            return method.Name switch
            {
                "TapError" or "TapErrorAsync" or "Recover" or "RecoverAsync" => true,
                // These run code for a success only, and never turn it into a failure.
                "Tap" or "TapAsync" => Include(FirstArgumentOf(call)),
                _ => false,
            };
        }

        if (ExtendedValueOf(call) is { } extended && types.OutcomeOf(extended.Value.Type) is { } outcome && OutcomeTypes.AreSame(outcome, types.OutcomeOf(call.Type)))
        {
            // A method for a task of any type, such as one that adds a timeout, does not know that it has a result.
            var isForAnyTask = types.IsTask(extended.DeclaredType) && types.OutcomeOf(extended.DeclaredType) is null;
            return !isForAnyTask || Include(extended.Value);
        }

        return GivesBackItsArgument(call) || Include(call.Instance);
    }

    /// <summary>
    /// Finds the checks that return the value they checked, such as <c>Assert.IsType&lt;Result&gt;(value)</c>.
    /// </summary>
    private bool GivesBackItsArgument(IInvocationOperation call) =>
        call.TargetMethod.OriginalDefinition.ReturnType is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } &&
        call.Arguments.Any(argument => WithoutConversion(argument.Value).Type is { } type &&
            (type.SpecialType == SpecialType.System_Object || types.OutcomeOf(type) is not null));

    private static (IOperation Value, ITypeSymbol DeclaredType)? ExtendedValueOf(IInvocationOperation call)
    {
        var declaration = call.TargetMethod.OriginalDefinition;
        if (declaration.IsExtensionMethod)
        {
            return FirstArgumentOf(call) is { } argument ? (WithoutConversion(argument), declaration.Parameters[0].Type) : null;
        }

        return call.Instance is { } instance && declaration.ContainingType.ExtensionParameter is { } parameter
            ? (WithoutConversion(instance), parameter.Type)
            : null;
    }

    // The arguments are in the order of the call, which named arguments can change.
    private static IOperation? FirstArgumentOf(IInvocationOperation call) =>
        call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 0)?.Value;

    private static IOperation WithoutConversion(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } conversion)
        {
            value = conversion.Operand;
        }

        return value;
    }
}
