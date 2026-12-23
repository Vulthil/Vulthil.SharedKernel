namespace Vulthil.Results;

/// <summary>
/// Provides extension methods for <see cref="Outcome{TValue, TError}"/>.
/// </summary>
public static partial class OutcomeExtensions
{
    /// <summary>
    /// Chains the success value into a subsequent operation with the same errors; otherwise propagates the failure.
    /// </summary>
    public static Outcome<T2, TError> Bind<T1, T2, TError>(this Outcome<T1, TError> outcome, Func<T1, Outcome<T2, TError>> bind)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        outcome.Fold(bind, static error => new(error), static error => new(error));

    /// <summary>
    /// Asynchronously chains the success value into a subsequent operation with the same errors; otherwise propagates the failure.
    /// </summary>
    public static Task<Outcome<T2, TError>> BindAsync<T1, T2, TError>(this Outcome<T1, TError> outcome, Func<T1, Task<Outcome<T2, TError>>> bind)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        outcome.Fold(
            bind,
            static error => Task.FromResult(new Outcome<T2, TError>(error)),
            static error => Task.FromResult(new Outcome<T2, TError>(error)));

    /// <inheritdoc cref="BindAsync{T1, T2, TError}(Outcome{T1, TError}, Func{T1, Task{Outcome{T2, TError}}})"/>
    public static async Task<Outcome<T2, TError>> BindAsync<T1, T2, TError>(this Task<Outcome<T1, TError>> outcomeTask, Func<T1, Outcome<T2, TError>> bind)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        (await outcomeTask.ConfigureAwait(false)).Bind(bind);

    /// <inheritdoc cref="BindAsync{T1, T2, TError}(Outcome{T1, TError}, Func{T1, Task{Outcome{T2, TError}}})"/>
    public static async Task<Outcome<T2, TError>> BindAsync<T1, T2, TError>(this Task<Outcome<T1, TError>> outcomeTask, Func<T1, Task<Outcome<T2, TError>>> bind)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        await (await outcomeTask.ConfigureAwait(false)).BindAsync(bind).ConfigureAwait(false);
}
