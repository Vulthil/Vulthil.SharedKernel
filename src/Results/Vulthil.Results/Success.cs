namespace Vulthil.Results;

/// <summary>
/// The success value of an operation that has nothing to return, for example
/// <c>Outcome&lt;Success, CancelBookingError&gt;</c>. The API layer answers it with <c>204 No Content</c>.
/// </summary>
public readonly record struct Success;
