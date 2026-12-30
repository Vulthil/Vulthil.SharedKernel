using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vulthil.xUnit;

/// <summary>
/// Follows the hosted services of one test host: which instances the host runs, which of them started, and which of them
/// the service provider reached when it was disposed.
/// </summary>
/// <remarks>
/// A marker is registered behind each hosted service, and the order of the host tells the state of the service from it:
/// <list type="bullet">
/// <item><description>A host starts its services one after the other until one fails, so a marker starts only when the
/// service in front of it started. A host that starts them concurrently calls every service, so then all of them count as
/// started.</description></item>
/// <item><description>A service provider disposes its services in the reverse order of their creation, so it disposes a
/// marker right before it disposes the service in front of it.</description></item>
/// </list>
/// </remarks>
internal sealed class HostedServiceTracker
{
    private readonly List<Marker> _markersInReverseOrder = [];
    private readonly AsyncLocal<bool> _isReading = new();
    private bool _isHostStarting;
    private bool _isRead;

    /// <summary>The services that the host runs, in registration order.</summary>
    public IEnumerable<IHostedService> Services =>
        Enumerable.Reverse(_markersInReverseOrder).Select(marker => marker.Service).OfType<IHostedService>();

    /// <summary>The services that started, the last one first.</summary>
    public IEnumerable<IHostedService> StartedServices =>
        _markersInReverseOrder.Where(marker => marker.IsStarted).Select(marker => marker.Service).OfType<IHostedService>();

    /// <summary>The services that the disposed service provider did not reach, the last one first.</summary>
    public IEnumerable<IHostedService> UndisposedServices =>
        _markersInReverseOrder.Where(marker => marker.AwaitsDisposal).Select(marker => marker.Service).OfType<IHostedService>();

    /// <summary>
    /// Registers this tracker, and a marker behind each hosted service of <paramref name="services"/>.
    /// </summary>
    /// <param name="services">The services of the host, with all of its hosted services.</param>
    public void Track(IServiceCollection services)
    {
        for (var index = services.Count - 1; index >= 0; index--)
        {
            var descriptor = services[index];
            if (descriptor.ServiceType != typeof(IHostedService) || descriptor.IsKeyedService)
            {
                continue;
            }

            // A service provider does not dispose an instance that it did not create.
            var marker = new Marker(this, awaitsDisposal: descriptor.ImplementationInstance is null);
            _markersInReverseOrder.Add(marker);
            if (descriptor.Lifetime == ServiceLifetime.Transient)
            {
                services[index] = ServiceDescriptor.Transient<IHostedService>(provider => CreateTransientService(marker, descriptor, provider));
            }

            services.Insert(index + 1, ServiceDescriptor.Singleton<IHostedService>(marker.Create));
        }

        services.AddSingleton(this);
    }

    /// <summary>
    /// Tells that the host starts now, so that it creates or takes the services that it runs.
    /// </summary>
    public void HostStarting()
    {
        _isHostStarting = true;
        _markersInReverseOrder.ForEach(marker => marker.IsStarted = false);
    }

    /// <summary>
    /// Reads the instances that the host runs, unless this is done or the host did not create all of them. It never
    /// creates a service.
    /// </summary>
    /// <param name="hostServices">The root service provider of the host.</param>
    public void ReadServices(IServiceProvider hostServices)
    {
        if (_isRead || !_markersInReverseOrder.TrueForAll(marker => marker.IsCreated))
        {
            return;
        }

        _isReading.Value = true;
        IHostedService[] services = [.. hostServices.GetServices<IHostedService>()];
        _isReading.Value = false;

        for (var index = 1; index < services.Length; index++)
        {
            if (services[index] is Marker marker)
            {
                marker.Service ??= services[index - 1];
            }
        }

        _isRead = true;
    }

    private IHostedService CreateTransientService(Marker marker, ServiceDescriptor descriptor, IServiceProvider provider)
    {
        if (_isReading.Value)
        {
            return UnreadService.Instance;
        }

        var service = HostedServicePauses.CreateService(descriptor, provider);
        if (_isHostStarting)
        {
            // Every later call is from someone else: a host takes its services once, before it starts the first one.
            marker.Service ??= service;
        }

        return service;
    }

    private sealed class Marker(HostedServiceTracker tracker, bool awaitsDisposal) : IHostedService, IDisposable
    {
        private IServiceProvider? _hostServices;

        public IHostedService? Service { get; set; }

        public bool IsCreated => _hostServices is not null;

        public bool IsStarted { get; set; }

        public bool AwaitsDisposal { get; private set; } = awaitsDisposal;

        public Marker Create(IServiceProvider hostServices)
        {
            _hostServices = hostServices;
            return this;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            IsStarted = true;

            // A test can dispose the host as soon as its last service started, and then the services cannot be read.
            tracker.ReadServices(_hostServices!);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => AwaitsDisposal = false;
    }

    /// <summary>
    /// Stands in for a transient service while the services are read, because a transient registration creates a new
    /// service for every caller.
    /// </summary>
    private sealed class UnreadService : IHostedService
    {
        public static readonly UnreadService Instance = new();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
