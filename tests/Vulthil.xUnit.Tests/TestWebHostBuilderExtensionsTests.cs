using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.UserSecrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.xUnit.Fixtures;
using Vulthil.xUnit.TestHost;

namespace Vulthil.xUnit.Tests;

public sealed class TestWebHostBuilderExtensionsTests : BaseUnitTestCase, IClassFixture<TestWebHostBuilderExtensionsTests.SettingsFiles>
{
    private const string ProjectSecret = "ProjectSecret";

    private readonly EmptyContainerHost _containerHost = new();
    private readonly SettingsFactory _factory;
    private readonly GenericHostFactory _genericHostFactory;

    public TestWebHostBuilderExtensionsTests(SettingsFiles files)
    {
        _factory = new SettingsFactory(_containerHost, files);
        _genericHostFactory = new GenericHostFactory(_containerHost, files);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        Environment.SetEnvironmentVariable(TestHostSettings.Probe, null);
        await _factory.DisposeAsync();
        await _genericHostFactory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public void AClearedSettingIsEmptyBeforeTheApplicationBuildsItsHost()
    {
        // Arrange
        Environment.SetEnvironmentVariable(TestHostSettings.Probe, "environment");
        _factory.Configure = builder => builder.ClearSetting(TestHostSettings.Probe);

        // Act
        var services = _factory.Services;

        // Assert
        EarlyProbeOf(services).ShouldBe(string.Empty);
        ProbeOf(services).ShouldBe(string.Empty);
    }

    [Fact]
    public void WithoutArgumentsAClearedSettingIsEmptyWhenTheHostIsBuilt()
    {
        // Arrange
        Environment.SetEnvironmentVariable(TestHostSettings.Probe, "environment");
        _factory.Configure = builder => builder
            .UseSetting(TestHostSettings.IgnoresArguments, bool.TrueString)
            .ClearSetting(TestHostSettings.Probe);

        // Act
        var services = _factory.Services;

        // Assert
        EarlyProbeOf(services).ShouldBe("environment");
        ProbeOf(services).ShouldBe(string.Empty);
    }

    [Fact]
    public void AClearedSettingWinsInAnApplicationWithAHostBuilder()
    {
        // Arrange
        Environment.SetEnvironmentVariable(TestHostSettings.Probe, "environment");
        _genericHostFactory.Configure = builder => builder.ClearSetting(TestHostSettings.Probe);

        // Act
        var services = _genericHostFactory.Services;

        // Assert
        ProbeOf(services).ShouldBe(string.Empty);
    }

    [Fact]
    public void AClearedSettingWinsOverASourceThatTheApplicationAdds()
    {
        // Arrange
        _factory.Configure = builder => builder.ClearSetting(ProjectSecret);

        // Act
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();

        // Assert
        configuration[ProjectSecret].ShouldBe(string.Empty);
    }

    [Fact]
    public async Task TheHostOfOneTestCanGiveAClearedSettingAValueAgain()
    {
        // Arrange
        _factory.Configure = builder => builder.ClearSetting(TestHostSettings.Probe);
        await using var derived = _factory.WithWebHostBuilder(builder => builder.UseSetting(TestHostSettings.Probe, "test"));

        // Act
        var services = derived.Services;

        // Assert
        EarlyProbeOf(services).ShouldBe("test");
        ProbeOf(services).ShouldBe("test");
    }

    [Fact]
    public void AHostReadsTheUserSecretsWhenTheyAreNotRemoved()
    {
        // Act
        var services = _factory.Services;

        // Assert
        ProbeOf(services).ShouldBe("user secrets");
    }

    [Fact]
    public void TheUserSecretsAreRemovedWhenTheHostIsBuilt()
    {
        // Arrange
        _factory.Configure = builder => builder.RemoveUserSecrets();

        // Act
        var services = _factory.Services;

        // Assert
        EarlyProbeOf(services).ShouldBe("user secrets");
        ProbeOf(services).ShouldBe("appsettings");
    }

    [Fact]
    public void TheUserSecretsAreRemovedInAnApplicationWithAHostBuilder()
    {
        // Arrange
        _genericHostFactory.Configure = builder => builder.RemoveUserSecrets();

        // Act
        var services = _genericHostFactory.Services;

        // Assert
        ProbeOf(services).ShouldBe("appsettings");
    }

    [Fact]
    public void TheOtherSettingsStayWhenTheUserSecretsAreRemoved()
    {
        // Arrange
        _factory.Configure = builder => builder.RemoveUserSecrets();

        // Act
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();

        // Assert
        configuration[ProjectSecret].ShouldBe("project");
        configuration[TestHostSettings.WrittenByTheApplication].ShouldBe(bool.TrueString);
    }

    private static string? ProbeOf(IServiceProvider services) => services.GetRequiredService<IConfiguration>()[TestHostSettings.Probe];

    private static string? EarlyProbeOf(IServiceProvider services) => services.GetRequiredService<EarlySettings>().Probe;

    public sealed class EmptyContainerHost : ContainerHost;

    /// <summary>
    /// The files that the applications of these tests read: a project folder with an <c>appsettings.json</c> and a
    /// <c>secrets.json</c> of its own, and the user secrets of an id that only these tests use.
    /// </summary>
    public sealed class SettingsFiles : IDisposable
    {
        private readonly DirectoryInfo _userSecretsFolder;

        public SettingsFiles()
        {
            UserSecretsId = typeof(Program).Assembly.GetCustomAttribute<UserSecretsIdAttribute>()!.UserSecretsId;
            ProjectFolder = Directory.CreateTempSubdirectory("vulthil-xunit-tests-").FullName;
            Write(Path.Combine(ProjectFolder, "appsettings.json"), TestHostSettings.Probe, "appsettings");
            Write(Path.Combine(ProjectFolder, "secrets.json"), ProjectSecret, "project");

            var userSecretsFile = PathHelper.GetSecretsPathFromSecretsId(UserSecretsId);
            _userSecretsFolder = Directory.CreateDirectory(Path.GetDirectoryName(userSecretsFile)!);
            Write(userSecretsFile, TestHostSettings.Probe, "user secrets");
        }

        public string UserSecretsId { get; }

        public string ProjectFolder { get; }

        public void Dispose()
        {
            _userSecretsFolder.Delete(recursive: true);
            Directory.Delete(ProjectFolder, recursive: true);
        }

        private static void Write(string file, string key, string value) =>
            File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, string> { [key] = value }));
    }

    public sealed class SettingsFactory(ContainerHost containerHost, SettingsFiles files) : BaseWebApplicationFactory<Program>(containerHost)
    {
        public Action<IWebHostBuilder> Configure { get; set; } = _ => { };

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => Configure(builder.UseContentRoot(files.ProjectFolder));
    }

    public sealed class GenericHostFactory(ContainerHost containerHost, SettingsFiles files) : BaseWebApplicationFactory<TestWebHostBuilderExtensionsTests>(containerHost)
    {
        public Action<IWebHostBuilder> Configure { get; set; } = _ => { };

        protected override IHostBuilder CreateHostBuilder() => new HostBuilder()
            .ConfigureAppConfiguration(configuration => configuration
                .AddJsonFile("appsettings.json")
                .AddUserSecrets(files.UserSecretsId)
                .AddEnvironmentVariables())
            .ConfigureWebHost(webHost => webHost.Configure(_ => { }));

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => Configure(builder.UseContentRoot(files.ProjectFolder));
    }
}
