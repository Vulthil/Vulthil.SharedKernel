using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vulthil.xUnit;

/// <summary>
/// Builds a test host through another host builder and follows the start of the host, so the code that starts it always
/// gets the reason when it does not start.
/// </summary>
/// <remarks>
/// An application with minimal hosting starts its host on a thread of its own and disposes the host when the start fails,
/// while the test waits for the result on another thread. These rules keep the reason from getting lost on the way:
/// <list type="bullet">
/// <item><description>The application cannot dispose its host before the test waits for the result.</description></item>
/// <item><description>A failure to dispose the host does not replace the start failure.</description></item>
/// <item><description><see cref="GetStartedHost"/> throws a start failure that the application caught itself.</description></item>
/// </list>
/// A process normally ends after a failed start or a failed disposal, but a test run goes on. So after a failed start, the
/// hosted services that already started are stopped before the host is disposed. After a failed disposal, the hosted
/// services that the service provider did not reach are disposed.
/// </remarks>
/// <param name="builder">The builder that builds the host.</param>
internal sealed class HostTrackingBuilder(IHostBuilder builder) : IHostBuilder
{
    private readonly TaskCompletionSource _startAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HostedServiceTracker _hostedServices = new();
    private IHost? _host;
    private ExceptionDispatchInfo? _startFailure;

    public IDictionary<object, object> Properties => builder.Properties;

    /// <summary>
    /// Builds the host.
    /// </summary>
    /// <returns>The host to start. Take the host to keep from <see cref="GetStartedHost"/>.</returns>
    public IHost Build()
    {
        builder.ConfigureServices((_, services) =>
        {
            TrackApplicationHost(services);
            _hostedServices.Track(services);
        });
        _host = builder.Build();
        return new HostToStart(this, _host);
    }

    /// <summary>
    /// Returns the host after its start, or throws the start failure that the application did not pass on.
    /// </summary>
    /// <returns>The host that the wrapped builder built.</returns>
    public IHost GetStartedHost()
    {
        _startFailure?.Throw();
        return _host ?? throw new InvalidOperationException("The host is not built.");
    }

    /// <summary>
    /// Disposes the host, if one was built, after its start failed.
    /// </summary>
    public void DisposeFailedHost()
    {
        // The start can fail before it is awaited, and then nothing else lets the application dispose its host.
        _startAwaited.TrySetResult();
        try
        {
            _host?.Dispose();
        }
        catch (Exception)
        {
            // An exception from here would replace the start failure, which is the one that the test must show.
        }
    }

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

    private void TrackApplicationHost(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IHost) && !descriptor.IsKeyedService);
        if (descriptor?.ImplementationFactory is { } createHost)
        {
            services[services.IndexOf(descriptor)] = ServiceDescriptor.Singleton<IHost>(
                provider => new ApplicationHost(this, (IHost)createHost(provider)));
        }
    }

    /// <summary>
    /// The host as the test sees it until the start is over.
    /// </summary>
    private sealed class HostToStart(HostTrackingBuilder tracker, IHost host) : IHost
    {
        public IServiceProvider Services => host.Services;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return host.StartAsync(cancellationToken);
            }
            finally
            {
                tracker._startAwaited.TrySetResult();
            }
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => host.StopAsync(cancellationToken);

        public void Dispose() => host.Dispose();
    }

    /// <summary>
    /// The host as the application sees it.
    /// </summary>
    private sealed class ApplicationHost(HostTrackingBuilder tracker, IHost host) : IHost, IAsyncDisposable
    {
        private TestHostScope.HostLifecycle? _lifecycle;

        public IServiceProvider Services => host.Services;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            tracker._startFailure = null;
            tracker._hostedServices.HostStarting();
            try
            {
                _lifecycle = host.Services.GetService<TestHostScope.HostLifecycle>();
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                tracker._startFailure = ExceptionDispatchInfo.Capture(exception);
                tracker._hostedServices.ReadServices(host.Services);
                if (_lifecycle is not null)
                {
                    // The lifecycle ends with the disposal: the hosts that it paused must not resume while a service
                    // that did not stop in time can still run.
                    await _lifecycle.StopServicesAsync(tracker._hostedServices.StartedServices.Where(service => service != _lifecycle)).ConfigureAwait(false);
                }

                throw;
            }
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => host.StopAsync(cancellationToken);

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            // The test cannot wait for the start without a service of the host. On a disposed host it would get an
            // ObjectDisposedException in place of the reason why the application gave up.
            await tracker._startAwaited.Task.ConfigureAwait(false);
            try
            {
                if (host is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    host.Dispose();
                }
            }
            catch (Exception)
            {
                // On .NET 10 the service provider stops at the first service that fails to dispose. Only the call that
                // gets the failure can tell that: a second call returns while the first one still disposes the services.
                if (_lifecycle is not null)
                {
                    await _lifecycle.DisposeServicesAsync(tracker._hostedServices.UndisposedServices.Where(service => service != _lifecycle)).ConfigureAwait(false);
                }

                // The application disposes its host while the start failure propagates, so an exception from here would
                // replace the failure that the test must show.
                if (tracker._startFailure is null)
                {
                    throw;
                }
            }
            finally
            {
                // The lifecycle is disposed after the services of the application, so the service provider of .NET 10
                // does not get there when one of them fails to dispose.
                if (_lifecycle is not null)
                {
                    await _lifecycle.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
