namespace Vulthil.Results;

/// <summary>
/// The success or failure of an operation, without its value. <see cref="Result"/> and
/// <see cref="Outcome{TValue, TError}"/> both implement it, so cross-cutting code, such as a pipeline behavior, can
/// handle every response type that can carry a failure in one way.
/// </summary>
public interface IOutcome
{
    /// <summary>
    /// Gets a value indicating whether the operation succeeded.
    /// </summary>
    bool IsSuccess { get; }

    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    bool IsFailure { get; }

    /// <summary>
    /// Gets the error of a failed operation. Returns <see cref="Error.None"/> when <see cref="IsSuccess"/> is
    /// <see langword="true"/>.
    /// </summary>
    Error Error { get; }
}
