using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.UserSecrets;
using Microsoft.Extensions.FileProviders;

namespace Vulthil.xUnit;

/// <summary>
/// Extension methods that control which settings a test host sees. Call them in
/// <see cref="BaseWebApplicationFactory{TEntryPoint}.ConfigureCustomWebHost(IWebHostBuilder)"/>.
/// </summary>
/// <remarks>
/// Both methods always work for code that reads a setting after <c>builder.Build()</c>. <c>Program.cs</c> can also read
/// a setting before that moment; the remarks of each method say what it gets there.
/// </remarks>
public static class TestWebHostBuilderExtensions
{
    private const string UserSecretsFileName = "secrets.json";

    /// <summary>
    /// Sets the setting <paramref name="key"/> to an empty string in the test host. The empty value wins over every
    /// other value of the setting: the appsettings files, the user secrets, the environment variables, and the sources
    /// that <c>Program.cs</c> adds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use it to turn off a part of the application that a setting turns on, for example a key vault that
    /// <c>Program.cs</c> adds as a configuration source when its address is set:
    /// <code>builder.ClearSetting("KeyVault:Url");</code>
    /// </para>
    /// <para>
    /// <c>Program.cs</c> sees the empty value from its first line when it gives its <c>args</c> to
    /// <c>WebApplication.CreateBuilder(args)</c>. In any other application, the setting is empty when the host is
    /// built, so code that reads it before that moment still gets the old value.
    /// </para>
    /// <para>
    /// The setting is empty and not missing, so test it with <see cref="string.IsNullOrEmpty(string)"/>. The settings
    /// below <paramref name="key"/> keep their values. A later <c>UseSetting</c> for the same key, for example in the
    /// host of one test, gives the setting a value again.
    /// </para>
    /// </remarks>
    /// <param name="builder">The web host builder of the test host.</param>
    /// <param name="key">The full key of the setting, for example <c>KeyVault:Url</c>.</param>
    /// <returns>The same <paramref name="builder"/>.</returns>
    public static IWebHostBuilder ClearSetting(this IWebHostBuilder builder, string key)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return builder.UseWinningSetting(key, string.Empty);
    }

    /// <summary>
    /// Removes the user secrets of the developer from the test host, so a test that needs one of them fails on the PC
    /// of the developer too, and not first in CI.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The test host runs in the Development environment, and ASP.NET Core reads the user secrets there. This method
    /// removes every user secrets file, also one that <c>Program.cs</c> adds with <c>AddUserSecrets</c>. A
    /// <c>secrets.json</c> file in any other folder, such as one of the project itself, stays.
    /// </para>
    /// <para>
    /// The secrets are gone when the host is built. Code in <c>Program.cs</c> that reads a setting before
    /// <c>builder.Build()</c> still gets the value of the user secrets. Give such a setting a value with
    /// <c>UseSetting</c>, or clear it with <see cref="ClearSetting"/>.
    /// </para>
    /// </remarks>
    /// <param name="builder">The web host builder of the test host.</param>
    /// <returns>The same <paramref name="builder"/>.</returns>
    public static IWebHostBuilder RemoveUserSecrets(this IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.ConfigureAppConfiguration(configuration =>
        {
            foreach (var source in configuration.Sources.OfType<JsonConfigurationSource>().Where(IsUserSecretsFile).ToList())
            {
                configuration.Sources.Remove(source);
            }
        });
    }

    /// <summary>
    /// Gives the test host a setting that wins over every other value of the setting.
    /// </summary>
    /// <remarks>
    /// <c>UseSetting</c> alone reaches an application only through its command-line arguments, and an application with
    /// <c>CreateHostBuilder</c> reads its appsettings files over it. So the last value that <c>UseSetting</c> gave the
    /// key also becomes the last configuration source when the host is built.
    /// </remarks>
    /// <param name="builder">The web host builder of the test host.</param>
    /// <param name="key">The full key of the setting.</param>
    /// <param name="value">The value of the setting.</param>
    /// <returns>The same <paramref name="builder"/>.</returns>
    internal static IWebHostBuilder UseWinningSetting(this IWebHostBuilder builder, string key, string value) => builder
        .UseSetting(key, value)
        .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection([KeyValuePair.Create(key, builder.GetSetting(key))]));

    private static bool IsUserSecretsFile(JsonConfigurationSource source)
    {
        if (source is not { Path: UserSecretsFileName, FileProvider: PhysicalFileProvider files })
        {
            return false;
        }

        var userSecretsFolder = Path.GetDirectoryName(Path.GetDirectoryName(PathHelper.GetSecretsPathFromSecretsId("any")));
        var parentFolder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(files.Root));
        return string.Equals(parentFolder, userSecretsFolder, StringComparison.OrdinalIgnoreCase);
    }
}
