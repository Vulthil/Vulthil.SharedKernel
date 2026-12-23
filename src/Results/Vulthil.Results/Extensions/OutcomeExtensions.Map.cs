namespace Vulthil.Results;

/// <summary>
/// Provides extension methods for <see cref="Outcome{TValue, TError}"/>.
/// </summary>
public static partial class OutcomeExtensions
{
    /// <summary>
    /// Transforms the value of a successful outcome using the provided mapping function; otherwise propagates the failure.
    /// </summary>
    public static Outcome<T2, TError> Map<T1, T2, TError>(this Outcome<T1, TError> outcome, Func<T1, T2> map)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        outcome.Fold<Outcome<T2, TError>>(value => new(map(value)), static error => new(error), static error => new(error));

    /// <summary>
    /// Asynchronously transforms the value of a successful outcome using the provided mapping function; otherwise propagates the failure.
    /// </summary>
    public static Task<Outcome<T2, TError>> MapAsync<T1, T2, TError>(this Outcome<T1, TError> outcome, Func<T1, Task<T2>> map)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        outcome.Fold(
            async value => new Outcome<T2, TError>(await map(value).ConfigureAwait(false)),
            static error => Task.FromResult(new Outcome<T2, TError>(error)),
            static error => Task.FromResult(new Outcome<T2, TError>(error)));

    /// <inheritdoc cref="MapAsync{T1, T2, TError}(Outcome{T1, TError}, Func{T1, Task{T2}})"/>
    public static async Task<Outcome<T2, TError>> MapAsync<T1, T2, TError>(this Task<Outcome<T1, TError>> outcomeTask, Func<T1, T2> map)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        (await outcomeTask.ConfigureAwait(false)).Map(map);

    /// <inheritdoc cref="MapAsync{T1, T2, TError}(Outcome{T1, TError}, Func{T1, Task{T2}})"/>
    public static async Task<Outcome<T2, TError>> MapAsync<T1, T2, TError>(this Task<Outcome<T1, TError>> outcomeTask, Func<T1, Task<T2>> map)
        where T1 : notnull
        where T2 : notnull
        where TError : notnull =>
        await (await outcomeTask.ConfigureAwait(false)).MapAsync(map).ConfigureAwait(false);
}
