using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.xUnit.Fixtures;
using Vulthil.xUnit.TestHost;

namespace Vulthil.xUnit.Tests;

public sealed class ContainerConnectionStringTests : BaseUnitTestCase
{
    private const string Key = "AppDb";
    private const string ContainerValue = "Host=container";

    private readonly OneContainerHost _containerHost = new();

    protected override ValueTask InitializeAsyncCore() => _containerHost.InitializeAsync();

    protected override async ValueTask DisposeAsyncCore()
    {
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApplicationGetsTheConnectionStringOfTheContainer(bool ignoresArguments)
    {
        // Arrange
        await using var factory = new MinimalHostFactory(_containerHost, ignoresArguments);
        await factory.InitializeAsync();

        // Act
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString(Key);

        // Assert
        connectionString.ShouldBe(ContainerValue);
    }

    [Fact]
    public async Task AnApplicationWithAHostBuilderGetsTheConnectionStringOfTheContainer()
    {
        // Arrange
        await using var factory = new GenericHostFactory(_containerHost);
        await factory.InitializeAsync();

        // Act
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString(Key);

        // Assert
        connectionString.ShouldBe(ContainerValue);
    }

    public sealed class OneContainerHost : ContainerHost
    {
        protected override void ConfigureContainers() => AddContainer<Container>();
    }

    public sealed class Container : ITestContainerWithConnectionString
    {
        public string ConnectionString => ContainerValue;

        public string ConnectionStringKey => Key;

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void ConfigureWebHost(IWebHostBuilder builder)
        {
        }

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    public sealed class MinimalHostFactory(ContainerHost containerHost, bool ignoresArguments) : BaseWebApplicationFactory<Program>(containerHost)
    {
        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) =>
            builder.UseSetting(TestHostSettings.IgnoresArguments, ignoresArguments.ToString());
    }

    public sealed class GenericHostFactory(ContainerHost containerHost) : BaseWebApplicationFactory<ContainerConnectionStringTests>(containerHost)
    {
        protected override IHostBuilder CreateHostBuilder() => new HostBuilder()
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection([new($"ConnectionStrings:{Key}", "Host=developer")]))
            .ConfigureWebHost(webHost => webHost.Configure(_ => { }));

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.UseContentRoot(AppContext.BaseDirectory);
    }
}
