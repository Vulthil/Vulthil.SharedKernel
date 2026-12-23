namespace Vulthil.Results;

/// <summary>
/// Declares the <see cref="Results.ErrorType"/> of an error record that derives from <see cref="Error"/>. The
/// <see cref="Error(string, string)"/> constructor takes the classification from it, and the API layer reads it to
/// document the status codes of an <see cref="Outcome{TValue, TError}"/>, so the response and its documentation cannot
/// differ. A derived record without its own declaration uses the one of its base record.
/// </summary>
/// <param name="errorType">The classification of the error.</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ErrorTypeAttribute(ErrorType errorType) : Attribute
{
    /// <summary>
    /// Gets the declared classification.
    /// </summary>
    public ErrorType ErrorType { get; } = errorType;
}
