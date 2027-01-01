namespace Vulthil.xUnit;

/// <summary>
/// An <see cref="IResettableResource"/> whose reset can have a time limit of its own instead of
/// <see cref="TestHostReset.StepTimeout"/>.
/// </summary>
internal interface IHasResetTimeout
{
    /// <summary>
    /// Gets the time limit of the reset, or <see langword="null"/> for <see cref="TestHostReset.StepTimeout"/>.
    /// </summary>
    TimeSpan? ResetTimeout { get; }
}
