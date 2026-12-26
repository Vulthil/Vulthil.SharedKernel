namespace Vulthil.SharedKernel;

/// <summary>
/// The names of the members that the API package adds to a problem response for an error, and that the HTTP package reads.
/// Both compile this file, so a name cannot differ between them.
/// </summary>
internal static class ProblemMembers
{
    /// <summary>
    /// The map from a field to the messages of its errors.
    /// </summary>
    public const string Errors = "errors";

    /// <summary>
    /// The map from a field to the codes of its errors, with the same keys and the same order as <see cref="Errors"/>.
    /// </summary>
    public const string ErrorCodes = "errorCodes";

    /// <summary>
    /// The name and the own properties of a public error record.
    /// </summary>
    public const string ErrorData = "errorData";

    /// <summary>
    /// The member of <see cref="ErrorData"/> with the name of the error record.
    /// </summary>
    public const string ErrorDataType = "$type";
}
