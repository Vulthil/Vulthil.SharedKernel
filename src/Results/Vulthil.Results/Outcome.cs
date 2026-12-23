#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace Vulthil.Results;

/// <summary>
/// The outcome of an operation: a success value, one of the errors that <typeparamref name="TError"/> lists, or a
/// <see cref="ValidationError"/>. Where a <see cref="Result{TValue}"/> can carry every <see cref="Results.Error"/>, an
/// outcome names the errors of its operation in its type.
/// </summary>
/// <remarks>
/// <para>
/// On .NET 11 and later the type is a C# union: a <see langword="switch"/> on an outcome matches the three cases, and the
/// compiler warns when a case is missing. On .NET 10 it is a plain class with the same members; use <c>Match</c>, or a
/// <see langword="switch"/> on <see cref="Value"/>.
/// </para>
/// <para>
/// Declare <typeparamref name="TError"/> as a <see langword="closed"/> record that derives from
/// <see cref="Results.Error"/> (<see langword="abstract"/> on .NET 10), with one derived record for each error. On
/// .NET 11 it can also be a union of records that derive from <see cref="Results.Error"/>.
/// </para>
/// <para>
/// Unlike <see cref="Result"/>, an outcome has value equality: two outcomes with equal cases are equal.
/// </para>
/// </remarks>
/// <typeparam name="TValue">The type of the success value. Use <see cref="Success"/> when there is no value.</typeparam>
/// <typeparam name="TError">The type that lists the errors of the operation.</typeparam>
#if NET11_0_OR_GREATER
[Union]
public sealed record Outcome<TValue, TError> : IOutcome, IUnion
#else
public sealed record Outcome<TValue, TError> : IOutcome
#endif
    where TValue : notnull
    where TError : notnull
{
    private readonly OutcomeCase _case;

    /// <summary>
    /// Initializes a successful outcome.
    /// </summary>
    /// <param name="value">The success value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public Outcome(TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);

        _case = OutcomeCase.Success;
        Value = value;
        Error = Error.None;
    }

    /// <summary>
    /// Initializes a failed outcome with one of the errors of the operation.
    /// </summary>
    /// <param name="value">The error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> does not carry a <see cref="Results.Error"/>, or it
    /// carries <see cref="Error.None"/>.</exception>
    public Outcome(TError value)
    {
        ArgumentNullException.ThrowIfNull(value);

        _case = OutcomeCase.Error;
        Value = value;
        Error = GetError(value);
    }

    /// <summary>
    /// Initializes a failed outcome with a validation error.
    /// </summary>
    /// <param name="value">The validation error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public Outcome(ValidationError value)
    {
        ArgumentNullException.ThrowIfNull(value);

        _case = OutcomeCase.Validation;
        Value = value;
        Error = value;
    }

    /// <summary>
    /// Gets the case this outcome holds: the <typeparamref name="TValue"/>, the <typeparamref name="TError"/> or the
    /// <see cref="ValidationError"/>. It is never <see langword="null"/>.
    /// </summary>
    public object Value { get; }

    /// <inheritdoc />
    public bool IsSuccess => _case == OutcomeCase.Success;

    /// <inheritdoc />
    public bool IsFailure => !IsSuccess;

    /// <inheritdoc />
    public Error Error { get; }

    /// <summary>
    /// Implicitly converts a value to a successful outcome.
    /// </summary>
    /// <param name="value">The success value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(TValue value) => new(value);

    /// <summary>
    /// Implicitly converts an error of the operation to a failed outcome.
    /// </summary>
    /// <param name="value">The error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(TError value) => new(value);

    /// <summary>
    /// Implicitly converts a validation error to a failed outcome.
    /// </summary>
    /// <param name="value">The validation error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(ValidationError value) => new(value);

    internal TOut Fold<TOut>(Func<TValue, TOut> onSuccess, Func<TError, TOut> onError, Func<ValidationError, TOut> onValidationError) =>
        _case switch
        {
            OutcomeCase.Success => onSuccess((TValue)Value),
            OutcomeCase.Error => onError((TError)Value),
            _ => onValidationError((ValidationError)Value),
        };

    private static Error GetError(TError value)
    {
        object? candidate = value;
#if NET11_0_OR_GREATER
        while (candidate is IUnion union)
        {
            candidate = union.Value;
        }
#endif

        return candidate is Error error && !ReferenceEquals(error, Error.None)
            ? error
            : throw new ArgumentException(
                $"The error case '{candidate?.GetType().ToString() ?? "null"}' of '{typeof(TError)}' must be a record that derives from '{typeof(Error)}', and not Error.None.",
                nameof(value));
    }

    private enum OutcomeCase
    {
        Success,
        Error,
        Validation,
    }
}
