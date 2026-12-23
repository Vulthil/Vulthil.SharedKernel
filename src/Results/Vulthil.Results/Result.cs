using System.Diagnostics.CodeAnalysis;

namespace Vulthil.Results;
/// <summary>
/// Represents the outcome of an operation that may succeed or fail.
/// </summary>
/// <remarks>
/// <see cref="Result"/> does not define value equality: two instances compare by reference, so two successful (or
/// two identically-failed) results built separately are never <c>Equals</c>-equal. Compare <see cref="IsSuccess"/>
/// and <see cref="Error"/> instead of the result itself. Value equality is tracked as a future breaking change.
/// </remarks>
public class Result : IOutcome
{
    /// <summary>
    /// Gets a value indicating whether the operation succeeded.
    /// </summary>
    public bool IsSuccess { get; }
    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    public bool IsFailure => !IsSuccess;
    /// <summary>
    /// Gets the error associated with a failed result.
    /// Returns <see cref="Error.None"/> when <see cref="IsSuccess"/> is <see langword="true"/>.
    /// </summary>
    public Error Error { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Result"/> class.
    /// </summary>
    /// <param name="isSuccess">Whether the result represents success.</param>
    /// <param name="error">The error, or <see cref="Error.None"/> for success.</param>
    /// <exception cref="ArgumentException">Thrown when the success state and error are inconsistent: a success
    /// carrying an error other than the <see cref="Error.None"/> instance, or a failure carrying the
    /// <see cref="Error.None"/> instance itself. The check is an identity check, so a custom error that merely
    /// looks like <see cref="Error.None"/> (e.g. an empty code and description) is accepted as a valid failure.</exception>
    protected internal Result(bool isSuccess, Error error)
    {
        if (isSuccess && !ReferenceEquals(error, Error.None) ||
            !isSuccess && ReferenceEquals(error, Error.None))
        {
            throw new ArgumentException("Invalid error", nameof(error));
        }

        IsSuccess = isSuccess;
        Error = error;
    }

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    /// <returns>A successful <see cref="Result"/>.</returns>
    public static Result Success() => new(true, Error.None);
    /// <summary>
    /// Creates a successful result containing the specified value.
    /// </summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="value">The success value.</param>
    /// <returns>A successful <see cref="Result{TValue}"/>.</returns>
    public static Result<TValue> Success<TValue>(TValue value) => new(value, true, Error.None);

    /// <summary>
    /// Creates a failed result with the specified error.
    /// </summary>
    /// <param name="error">The error describing the failure.</param>
    /// <returns>A failed <see cref="Result"/>.</returns>
    public static Result Failure(Error error) => new(false, error);
    /// <summary>
    /// Creates a failed result of the specified value type.
    /// </summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="error">The error describing the failure.</param>
    /// <returns>A failed <see cref="Result{TValue}"/>.</returns>
    public static Result<TValue> Failure<TValue>(Error error) => new(default, false, error);

    /// <summary>
    /// Creates a failed result from a validation error.
    /// </summary>
    /// <param name="error">The validation error.</param>
    /// <returns>A failed <see cref="Result"/>.</returns>
    public static Result ValidationFailure(ValidationError error) => Failure(error);
    /// <summary>
    /// Creates a failed result of the specified value type from a validation error.
    /// </summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="error">The validation error.</param>
    /// <returns>A failed <see cref="Result{TValue}"/>.</returns>
    public static Result<TValue> ValidationFailure<TValue>(ValidationError error) => Failure<TValue>(error);
}

/// <summary>
/// Represents the outcome of an operation that returns a value of type <typeparamref name="TValue"/> on success.
/// </summary>
/// <typeparam name="TValue">The type of the success value.</typeparam>
/// <remarks>
/// Like <see cref="Result"/>, <see cref="Result{TValue}"/> does not define value equality: two instances compare
/// by reference, even when they carry the same value or error. Compare <see cref="Result.IsSuccess"/> and
/// <see cref="Value"/>/<see cref="Result.Error"/> instead of the result itself. Value equality is tracked as a
/// future breaking change.
/// </remarks>
public class Result<TValue> : Result
{
#pragma warning disable IDE0032 // Use auto property
    private readonly TValue? _value;
#pragma warning restore IDE0032

    /// <summary>
    /// Gets the value of a successful result.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when accessing the value of a failed result.</exception>
    [NotNull]
    public TValue Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException("The value of a failure result can't be accessed.");

    /// <summary>
    /// Initializes a new instance of the <see cref="Result{TValue}"/> class.
    /// </summary>
    /// <param name="value">The success value, or <see langword="default"/> for failures.</param>
    /// <param name="isSuccess">Whether the result represents success.</param>
    /// <param name="error">The error, or <see cref="Error.None"/> for success.</param>
    protected internal Result(TValue? value, bool isSuccess, Error error)
        : base(isSuccess, error) => _value = value;

    /// <summary>
    /// Implicitly converts a value to a successful result.
    /// </summary>
    /// <remarks>
    /// A <see langword="null"/> value throws instead of becoming a failure: the conversion looks like an ordinary
    /// assignment, so a failure that it picked would be easy to miss. To turn a value that may be
    /// <see langword="null"/> into a result, call <c>ToResult(error)</c> with the error that fits, or
    /// <see cref="Result.Failure{TValue}"/>.
    /// </remarks>
    /// <param name="value">The value to convert.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static implicit operator Result<TValue>(TValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Success(value);
    }

}

