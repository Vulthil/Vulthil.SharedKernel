namespace Vulthil.xUnit.TestHost;

/// <summary>
/// Work that the application does between the build and the start of its host, registered by a test.
/// </summary>
/// <param name="Run">The work to do.</param>
public sealed record StartupStep(Action Run);
