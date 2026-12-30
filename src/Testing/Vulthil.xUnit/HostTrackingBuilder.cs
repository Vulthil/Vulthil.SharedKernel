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
/// A process normally ends after a failed start, but a test run goes on. So the hosted services that already started are
/// stopped before the host is disposed.
/// </remarks>
/// <param name="builder">The builder that builds the host.</param>
internal sealed class HostTrackingBuilder(IHostBuilder builder) : IHostBuilder
{
    private readonly TaskCompletionSource _startAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StartProgress _startProgress = new();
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
            TrackHostedServices(services);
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

    private void TrackHostedServices(IServiceCollection services)
    {
        // Each call of a transient registration gives a new instance, so the instance that runs cannot be found to stop
        // it. Without the progress no service counts as started, and then no service is created only to stop it.
        if (services.Any(descriptor => IsHostedService(descriptor) && descriptor.Lifetime != ServiceLifetime.Singleton))
        {
            return;
        }

        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (IsHostedService(services[index]))
            {
                services.Insert(index + 1, ServiceDescriptor.Singleton<IHostedService>(_startProgress));
            }
        }
    }

    private static bool IsHostedService(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService) && !descriptor.IsKeyedService;

    /// <summary>
    /// Counts the hosted services that started. It is registered behind each of them, and a host starts its services one
    /// after the other until one fails. A host that starts them concurrently calls every service, so then all of them
    /// count.
    /// </summary>
    private sealed class StartProgress : IHostedService
    {
        private int _startedServices;

        public int StartedServices => _startedServices;

        public void Reset() => _startedServices = 0;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _startedServices);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
            tracker._startProgress.Reset();
            try
            {
                _lifecycle = host.Services.GetService<TestHostScope.HostLifecycle>();
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                tracker._startFailure = ExceptionDispatchInfo.Capture(exception);
                await StopStartedServicesAsync().ConfigureAwait(false);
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
            catch (Exception) when (tracker._startFailure is not null)
            {
                // The application disposes its host while the start failure propagates, so an exception from here would
                // replace the failure that the test must show.
            }
            finally
            {
                // On .NET 10 the service provider stops at the first service that fails to dispose. It disposes the
                // lifecycle after the services of the application, so it would never get there.
                if (_lifecycle is not null)
                {
                    await _lifecycle.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task StopStartedServicesAsync()
        {
            var startedServices = tracker._startProgress.StartedServices;
            if (_lifecycle is null || startedServices == 0)
            {
                return;
            }

            // The lifecycle ends with the disposal: the hosts that it paused must not resume while a service that did
            // not stop in time can still run.
            await _lifecycle.StopServicesAsync(host.Services.GetServices<IHostedService>()
                .Where(service => service != tracker._startProgress)
                .Take(startedServices)
                .Where(service => service != _lifecycle)
                .Reverse()).ConfigureAwait(false);
        }
    }
}
