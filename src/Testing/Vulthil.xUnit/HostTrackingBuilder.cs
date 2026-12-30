using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vulthil.xUnit;

/// <summary>
/// Forwards to another host builder and remembers the host it built, so a caller that hands the builder to code that
/// builds and starts the host can still reach the host when the start fails.
/// </summary>
/// <param name="builder">The builder that builds the host.</param>
internal sealed class HostTrackingBuilder(IHostBuilder builder) : IHostBuilder
{
    /// <summary>
    /// Gets the host that <see cref="Build"/> returned, or <see langword="null"/> when no host was built.
    /// </summary>
    public IHost? Host { get; private set; }

    public IDictionary<object, object> Properties => builder.Properties;

    public IHost Build() => Host = builder.Build();

    public IHostBuilder ConfigureHostConfiguration(Action<IConfigurationBuilder> configureDelegate)
    {
        builder.ConfigureHostConfiguration(configureDelegate);
        return this;
    }

    public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, IConfigurationBuilder> configureDelegate)
    {
        builder.ConfigureAppConfiguration(configureDelegate);
        return this;
    }

    public IHostBuilder ConfigureServices(Action<HostBuilderContext, IServiceCollection> configureDelegate)
    {
        builder.ConfigureServices(configureDelegate);
        return this;
    }

    public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory)
        where TContainerBuilder : notnull
    {
        builder.UseServiceProviderFactory(factory);
        return this;
    }

    public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, IServiceProviderFactory<TContainerBuilder>> factory)
        where TContainerBuilder : notnull
    {
        builder.UseServiceProviderFactory(factory);
        return this;
    }

    public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate)
    {
        builder.ConfigureContainer(configureDelegate);
        return this;
    }
}
