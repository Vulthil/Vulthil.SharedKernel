namespace Vulthil.Results;

/// <summary>
/// Provides extension methods for <see cref="Outcome{TValue, TError}"/>.
/// </summary>
public static partial class OutcomeExtensions
{
    /// <summary>
    /// Returns a value produced by the function for the case the outcome holds: the success value, an error of the
    /// operation, or a validation error.
    /// </summary>
    public static TOut Match<TValue, TError, TOut>(this Outcome<TValue, TError> outcome, Func<TValue, TOut> onSuccess, Func<TError, TOut> onError, Func<ValidationError, TOut> onValidationError)
        where TValue : notnull
        where TError : notnull =>
        outcome.Fold(onSuccess, onError, onValidationError);

    /// <summary>
    /// Invokes the action for the case the outcome holds: the success value, an error of the operation, or a validation
    /// error.
    /// </summary>
    public static void Match<TValue, TError>(this Outcome<TValue, TError> outcome, Action<TValue> onSuccess, Action<TError> onError, Action<ValidationError> onValidationError)
        where TValue : notnull
        where TError : notnull =>
        outcome.Fold(value => Invoke(onSuccess, value), error => Invoke(onError, error), error => Invoke(onValidationError, error));

    /// <summary>
    /// Asynchronously returns a value produced by the function for the case the outcome holds: the success value, an
    /// error of the operation, or a validation error.
    /// </summary>
    public static Task<TOut> MatchAsync<TValue, TError, TOut>(this Outcome<TValue, TError> outcome, Func<TValue, Task<TOut>> onSuccess, Func<TError, Task<TOut>> onError, Func<ValidationError, Task<TOut>> onValidationError)
        where TValue : notnull
        where TError : notnull =>
        outcome.Fold(onSuccess, onError, onValidationError);

    /// <inheritdoc cref="MatchAsync{TValue, TError, TOut}(Outcome{TValue, TError}, Func{TValue, Task{TOut}}, Func{TError, Task{TOut}}, Func{ValidationError, Task{TOut}})"/>
    public static async Task<TOut> MatchAsync<TValue, TError, TOut>(this Task<Outcome<TValue, TError>> outcomeTask, Func<TValue, TOut> onSuccess, Func<TError, TOut> onError, Func<ValidationError, TOut> onValidationError)
        where TValue : notnull
        where TError : notnull =>
        (await outcomeTask.ConfigureAwait(false)).Match(onSuccess, onError, onValidationError);

    /// <inheritdoc cref="MatchAsync{TValue, TError, TOut}(Outcome{TValue, TError}, Func{TValue, Task{TOut}}, Func{TError, Task{TOut}}, Func{ValidationError, Task{TOut}})"/>
    public static async Task<TOut> MatchAsync<TValue, TError, TOut>(this Task<Outcome<TValue, TError>> outcomeTask, Func<TValue, Task<TOut>> onSuccess, Func<TError, Task<TOut>> onError, Func<ValidationError, Task<TOut>> onValidationError)
        where TValue : notnull
        where TError : notnull =>
        await (await outcomeTask.ConfigureAwait(false)).MatchAsync(onSuccess, onError, onValidationError).ConfigureAwait(false);

    private static Success Invoke<T>(Action<T> action, T argument)
    {
        action(argument);
        return default;
    }
}
