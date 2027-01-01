namespace Vulthil.xUnit.TestHost;

/// <summary>
/// The settings that the application read before it built its host.
/// </summary>
/// <param name="Probe">The value of <see cref="TestHostSettings.Probe"/>.</param>
public sealed record EarlySettings(string? Probe);
