using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Vulthil.Results.Analyzers;

/// <summary>
/// Finds the results that other code already handled, for example the function of <c>TapError</c> or a check in a test.
/// </summary>
internal sealed class HandledResults(OutcomeTypes types)
{
    /// <summary>
    /// Finds out if some code already got the failure of <paramref name="value"/>. Dropping such a value loses nothing.
    /// </summary>
    public bool AreSeen(IOperation? value) => AreHandled(value, isTapErrorEnough: true);

    /// <summary>
    /// Finds out if some code already checked <paramref name="value"/>, replaced its failure, or made it as a success. A
    /// function that only gets the error, such as the one of <c>TapError</c>, leaves the failure in the result.
    /// </summary>
    public bool AreChecked(IOperation? value) => AreHandled(value, isTapErrorEnough: false);

    private bool AreHandled(IOperation? value, bool isTapErrorEnough) => value switch
    {
        IAwaitOperation awaited => AreHandled(awaited.Operation, isTapErrorEnough),
        IConversionOperation conversion => AreHandled(conversion.Operand, isTapErrorEnough),
        IConditionalAccessOperation access => AreHandled(access.WhenNotNull, isTapErrorEnough),
        IInvocationOperation call => IsResultOfCallHandled(call, isTapErrorEnough),
        _ => false,
    };

    private bool IsResultOfCallHandled(IInvocationOperation call, bool isTapErrorEnough)
    {
        var method = call.TargetMethod;
        if (types.IsOfThePackage(method))
        {
            return method.Name switch
            {
                "Recover" or "RecoverAsync" => true,
                "Success" when !isTapErrorEnough => true,
                "TapError" or "TapErrorAsync" when isTapErrorEnough => true,
                // These run code and give the same result back.
                "Tap" or "TapAsync" or "TapError" or "TapErrorAsync" => AreHandled(FirstArgumentOf(call), isTapErrorEnough),
                _ => false,
            };
        }

        if (ExtendedValueOf(call) is { } extended && types.OutcomeOf(extended.Value.Type) is { } outcome && OutcomeTypes.AreSame(outcome, types.OutcomeOf(call.Type)))
        {
            // A method for a task of any type, such as one that adds a timeout, does not know that it has a result.
            var isForAnyTask = types.IsTask(extended.DeclaredType) && types.OutcomeOf(extended.DeclaredType) is null;
            return !isForAnyTask || AreHandled(extended.Value, isTapErrorEnough);
        }

        return GivesBackItsArgument(call) || AreHandled(call.Instance, isTapErrorEnough);
    }

    /// <summary>
    /// Finds the checks that return the value they checked, such as <c>Assert.IsType&lt;Result&gt;(value)</c>.
    /// </summary>
    private bool GivesBackItsArgument(IInvocationOperation call) =>
        call.TargetMethod.OriginalDefinition.ReturnType is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } &&
        call.Arguments.Any(argument => argument.Value.WithoutConversion().Type is { } type &&
            (type.SpecialType == SpecialType.System_Object || types.OutcomeOf(type) is not null));

    private static (IOperation Value, ITypeSymbol DeclaredType)? ExtendedValueOf(IInvocationOperation call)
    {
        var declaration = call.TargetMethod.OriginalDefinition;
        if (declaration.IsExtensionMethod)
        {
            return FirstArgumentOf(call) is { } argument ? (argument.WithoutConversion(), declaration.Parameters[0].Type) : null;
        }

        return call.Instance is { } instance && declaration.ContainingType.ExtensionParameter is { } parameter
            ? (instance.WithoutConversion(), parameter.Type)
            : null;
    }

    // The arguments are in the order of the call, which named arguments can change.
    private static IOperation? FirstArgumentOf(IInvocationOperation call) =>
        call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Ordinal == 0)?.Value;
}
