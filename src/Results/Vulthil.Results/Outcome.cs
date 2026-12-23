#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif
using System.Text.Json.Serialization;

namespace Vulthil.Results;

/// <summary>
/// The outcome of an operation: a success value, one of the errors that <typeparamref name="TError"/> lists, or a
/// <see cref="ValidationError"/>. Where a <see cref="Result{TValue}"/> can carry every <see cref="Results.Error"/>, an
/// outcome names the errors of its operation in its type.
/// </summary>
/// <remarks>
/// <para>
/// On .NET 11 and later the type is a C# union: a <see langword="switch"/> on an outcome matches the three cases, and the
/// compiler warns when a case is missing. On .NET 10 it is a plain struct with the same members; use <c>Match</c>, or a
/// <see langword="switch"/> on its <c>Value</c>.
/// </para>
/// <para>
/// Declare <typeparamref name="TError"/> as a <see langword="closed"/> record that derives from
/// <see cref="Results.Error"/> (<see langword="abstract"/> on .NET 10), with one derived record for each error. On
/// .NET 11 it can also be a union of records that derive from <see cref="Results.Error"/>.
/// </para>
/// <para>
/// A <see langword="default"/> outcome holds no case. It counts as a failure, and its <see cref="Error"/> throws.
/// </para>
/// <para>
/// An outcome has no JSON form: <see cref="OutcomeJsonConverter"/> throws, so that a failed outcome cannot leave an
/// endpoint as a successful response.
/// </para>
/// </remarks>
/// <typeparam name="TValue">The type of the success value. Use <see cref="Success"/> when there is no value.</typeparam>
/// <typeparam name="TError">The type that lists the errors of the operation.</typeparam>
[JsonConverter(typeof(OutcomeJsonConverter))]
#if NET11_0_OR_GREATER
public union Outcome<TValue, TError>(TValue, TError, ValidationError) : IOutcome, IEquatable<Outcome<TValue, TError>>
#else
public readonly partial struct Outcome<TValue, TError> : IOutcome, IEquatable<Outcome<TValue, TError>>
#endif
    where TValue : notnull
    where TError : notnull
{
    /// <inheritdoc />
    public bool IsSuccess => !IsFailure;

    /// <inheritdoc />
    /// <remarks>
    /// The test is for the failure cases, because a value type such as <see cref="object"/> would also match an error.
    /// </remarks>
    public bool IsFailure => Value is null or ValidationError or TError;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The outcome is a <see langword="default"/> outcome, or its error case
    /// does not carry a <see cref="Results.Error"/>.</exception>
    public Error Error => IsSuccess ? Error.None : GetError(Value);

    /// <summary>
    /// Implicitly converts a value to a successful outcome.
    /// </summary>
    /// <param name="value">The success value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(value);
    }

    /// <summary>
    /// Implicitly converts an error of the operation to a failed outcome.
    /// </summary>
    /// <param name="value">The error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(TError value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(value);
    }

    /// <summary>
    /// Implicitly converts a validation error to a failed outcome.
    /// </summary>
    /// <param name="value">The validation error.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Outcome<TValue, TError>(ValidationError value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(value);
    }

    /// <summary>
    /// Determines whether two outcomes hold equal cases.
    /// </summary>
    /// <param name="left">The first outcome.</param>
    /// <param name="right">The second outcome.</param>
    /// <returns><see langword="true"/> if the cases are equal; otherwise <see langword="false"/>.</returns>
    public static bool operator ==(Outcome<TValue, TError> left, Outcome<TValue, TError> right) => left.Equals(right);

    /// <summary>
    /// Determines whether two outcomes hold different cases.
    /// </summary>
    /// <param name="left">The first outcome.</param>
    /// <param name="right">The second outcome.</param>
    /// <returns><see langword="true"/> if the cases are different; otherwise <see langword="false"/>.</returns>
    public static bool operator !=(Outcome<TValue, TError> left, Outcome<TValue, TError> right) => !left.Equals(right);

    /// <inheritdoc />
    public bool Equals(Outcome<TValue, TError> other) => Equals(Value, other.Value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Outcome<TValue, TError> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Value?.GetHashCode() ?? 0;

    internal TOut Fold<TOut>(Func<TValue, TOut> onSuccess, Func<TError, TOut> onError, Func<ValidationError, TOut> onValidationError) =>
        Value switch
        {
            ValidationError validationError => onValidationError(validationError),
            TError error => onError(error),
            TValue value => onSuccess(value),
            _ => throw new InvalidOperationException(NoCaseMessage),
        };

    private const string NoCaseMessage = "The outcome holds no case. It is a default outcome, or it was created with null.";

    private static Error GetError(object? failure)
    {
#if NET11_0_OR_GREATER
        while (failure is IUnion union)
        {
            failure = union.Value;
        }
#endif

        return failure switch
        {
            Error error when !ReferenceEquals(error, Error.None) => error,
            null => throw new InvalidOperationException(NoCaseMessage),
            _ => throw new InvalidOperationException(
                $"The error case '{failure.GetType()}' of '{typeof(TError)}' must be a record that derives from '{typeof(Error)}', and not Error.None."),
        };
    }
}
