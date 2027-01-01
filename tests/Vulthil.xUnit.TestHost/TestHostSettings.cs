namespace Vulthil.xUnit.TestHost;

/// <summary>
/// The settings that a test gives to the application.
/// </summary>
public static class TestHostSettings
{
    /// <summary>
    /// Set to <see langword="true"/>, the application catches every failure and ends normally.
    /// </summary>
    public const string CatchesFailures = "CatchesFailures";

    /// <summary>
    /// Set to <see langword="true"/>, the application does not give its arguments to the application builder.
    /// </summary>
    public const string IgnoresArguments = "IgnoresArguments";

    /// <summary>
    /// A setting that the application reads before it builds its host. See <see cref="EarlySettings"/>.
    /// </summary>
    public const string Probe = "Probe";

    /// <summary>
    /// A setting that the application writes itself before it builds its host.
    /// </summary>
    public const string WrittenByTheApplication = "WrittenByTheApplication";
}
