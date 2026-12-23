#if !NET11_0_OR_GREATER
namespace Vulthil.Results;

// The members that the compiler generates for the union on .NET 11. They must have the same shape, because a library
// built for .NET 10 also runs against the .NET 11 assembly.
public readonly partial struct Outcome<TValue, TError>
{
    /// <summary>
    /// Initializes a successful outcome.
    /// </summary>
    /// <param name="value">The success value.</param>
    public Outcome(TValue value) => Value = value;

    /// <summary>
    /// Initializes a failed outcome with one of the errors of the operation.
    /// </summary>
    /// <param name="value">The error.</param>
    public Outcome(TError value) => Value = value;

    /// <summary>
    /// Initializes a failed outcome with a validation error.
    /// </summary>
    /// <param name="value">The validation error.</param>
    public Outcome(ValidationError value) => Value = value;

    /// <summary>
    /// Gets the case this outcome holds: the <typeparamref name="TValue"/>, the <typeparamref name="TError"/> or the
    /// <see cref="ValidationError"/>. It is <see langword="null"/> only for a <see langword="default"/> outcome.
    /// </summary>
    public object? Value { get; }
}
#endif
