using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Vulthil.Extensions.Hosting;
using Vulthil.xUnit.Fixtures;
using Vulthil.xUnit.TestHost;

namespace Vulthil.xUnit.Tests;

/// <summary>
/// Covers an application with minimal hosting that fails to start. It disposes its host on its own thread, so every host
/// of these tests is only awaited after the application had the time to do that.
/// </summary>
public sealed class FailedMinimalHostStartTests : BaseUnitTestCase
{
    private const string StartFailure = "The host does not start.";
    private const string DisposeFailure = "The service does not dispose.";

    private readonly EmptyContainerHost _containerHost = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly MinimalHostFactory _factory;

    public FailedMinimalHostStartTests() => _factory = new MinimalHostFactory(_containerHost);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _factory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(typeof(FailingService))]
    [InlineData(typeof(ServiceThatCannotBeCreated))]
    public void TheFailureOfAHostedServiceIsThrown(Type serviceType)
    {
        // Arrange
        _factory.AppServices = services => services.AddSingleton(typeof(IHostedService), serviceType);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
    }

    [Fact]
    public void TheFailureOfAnOptionsValidationAtTheStartIsThrown()
    {
        // Arrange
        _factory.AppServices = services => services.AddOptions<WorkerOptions>().Validate(options => options.Name is not null, StartFailure).ValidateOnStart();

        // Act
        var exception = Should.Throw<OptionsValidationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
    }

    [Fact]
    public void AFailureOfTheApplicationBeforeTheStartIsThrown()
    {
        // Arrange
        _factory.AppServices = services => services.AddSingleton(new StartupStep(() => throw new InvalidOperationException(StartFailure)));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
    }

    [Fact]
    public void AStartFailureThatTheApplicationCatchesIsThrown()
    {
        // Arrange
        _factory.ApplicationCatchesFailures = true;
        _factory.AppServices = services => services.AddHostedService<FailingService>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
    }

    [Fact]
    public void AFailedDisposeDoesNotHideTheStartFailure()
    {
        // Arrange
        _factory.AppServices = services => services
            .AddHostedService(_ => new Worker(_log, "broken", onDispose: FailToDispose))
            .AddHostedService<FailingService>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheSharedHostRunsAgainAfterADerivedHostFailedToStart(bool applicationCatchesFailures, bool failsToDispose)
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService(_ => new Worker(_log, "shared"));
        _ = _factory.Services;
        await using var derived = _factory.WithWebHostBuilder(_ => { });
        _factory.ApplicationCatchesFailures = applicationCatchesFailures;
        _factory.AppServices = services => services
            .AddHostedService(_ => new Worker(_log, "derived", onDispose: failsToDispose ? FailToDispose : null))
            .AddHostedService<FailingService>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => derived.Services);
        var afterTheFailure = _log.ToArray();
        await _factory.ResetAsync();

        // Assert
        exception.Message.ShouldBe(StartFailure);
        afterTheFailure.ShouldBe(["start:shared", "stop:shared", "start:derived", "stop:derived", "dispose:derived", "start:shared"]);
        _log.Skip(afterTheFailure.Length).ShouldBe(["stop:shared", "start:shared"]);
    }

    [Fact]
    public async Task ATransientServiceOfTheSharedHostRunsAgainAfterADerivedHostFailedToStart()
    {
        // Arrange
        var createdServices = 0;
        _factory.AppServices = services => services.AddTransient<IHostedService>(_ => new Worker(_log, $"shared{++createdServices}"));
        _ = _factory.Services;
        await using var derived = _factory.WithWebHostBuilder(_ => { });
        _factory.AppServices = services => services.AddHostedService<FailingService>();

        // Act
        Should.Throw<InvalidOperationException>(() => derived.Services);
        await _factory.ResetAsync();

        // Assert
        _log.ShouldBe(["start:shared1", "stop:shared1", "start:shared1", "stop:shared1", "start:shared1"]);
    }

    [Fact]
    public async Task TheSharedHostRunsAgainAfterADerivedHostThatIsNotStoppedFailsToDispose()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService(_ => new Worker(_log, "shared"));
        _ = _factory.Services;
        await using var derived = _factory.WithWebHostBuilder(_ => { });
        _factory.AppServices = services => services.AddHostedService(_ => new Worker(_log, "derived", onDispose: FailToDispose));
        var derivedHost = derived.Services.GetRequiredService<IHost>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(derivedHost.Dispose);
        var afterTheDisposal = _log.ToArray();
        await _factory.ResetAsync();

        // Assert
        exception.Message.ShouldBe(DisposeFailure);
        afterTheDisposal.ShouldBe(["start:shared", "stop:shared", "start:derived", "dispose:derived", "start:shared"]);
        _log.Skip(afterTheDisposal.Length).ShouldBe(["stop:shared", "start:shared"]);
    }

    [Fact]
    public void NoHostedServiceRunsOnAfterAFailedStart()
    {
        // Arrange
        using var pollingService = new PollingService();
        _factory.AppServices = services => services
            .AddHostedService(_ => pollingService)
            .AddSingleton<IHostedService>(_ => new Worker(_log, "first"))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "second", onDispose: FailToDispose))
            .AddHostedService<FailingService>()
            .AddSingleton<IHostedService>(_ => new Worker(_log, "never started"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
        pollingService.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
        _log.Where(entry => !entry.StartsWith("dispose:", StringComparison.Ordinal)).ShouldBe(["start:first", "start:second", "stop:second", "stop:first"]);
    }

    [Fact]
    public void AHostWithATransientHostedServiceStopsItsServicesAfterAFailedStart()
    {
        // Arrange
        using var pollingService = new PollingService();
        var createdServices = 0;
        _factory.AppServices = services => services
            .AddHostedService(_ => pollingService)
            .AddTransient<IHostedService>(_ => new Worker(_log, $"transient{++createdServices}", onDispose: FailToDispose))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "singleton"))
            .AddTransient<IHostedService, FailingService>()
            .AddTransient<IHostedService>(_ => new Worker(_log, "never started"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
        createdServices.ShouldBe(1);
        pollingService.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
        _log.Where(entry => !entry.StartsWith("dispose:", StringComparison.Ordinal))
            .ShouldBe(["start:transient1", "start:singleton", "stop:singleton", "stop:transient1"]);
    }

    [Fact]
    public async Task NoHostedServiceRunsOnAfterAHostThatIsNotStoppedFailsToDispose()
    {
        // Arrange
        using var pollingService = new PollingService();
        _factory.AppServices = services => services
            .AddHostedService(_ => pollingService)
            .AddSingleton<IHostedService>(new Worker(_log, "instance"))
            .AddTransient<IHostedService>(_ => new Worker(_log, "transient"))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "singleton"))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "broken", onDispose: FailToDispose))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "last"));
        var host = _factory.Services.GetRequiredService<IHost>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(host.Dispose);
        await Task.WhenAny(pollingService.ExecuteTask.ShouldNotBeNull()).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

        // Assert
        exception.Message.ShouldBe(DisposeFailure);
        _log.Where(entry => !entry.StartsWith("start:", StringComparison.Ordinal))
            .ShouldBe(["dispose:last", "dispose:broken", "dispose:singleton", "dispose:transient"]);
    }

    private static void FailToDispose() => throw new InvalidOperationException(DisposeFailure);

    public sealed class EmptyContainerHost : ContainerHost;

    public sealed class MinimalHostFactory(ContainerHost containerHost) : BaseWebApplicationFactory<Program>(containerHost)
    {
        public Action<IServiceCollection> AppServices { get; set; } = _ => { };

        public bool ApplicationCatchesFailures { get; set; }

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder
            .UseSetting(TestHostSettings.CatchesFailures, ApplicationCatchesFailures.ToString())
            .ConfigureServices(services => AppServices(services));

        protected override IHost CreateHost(IHostBuilder builder) => base.CreateHost(new LateHostBuilder(builder));
    }

    /// <summary>
    /// Returns the built host only after the application disposed it, or had the time to do so.
    /// </summary>
    public sealed class LateHostBuilder(IHostBuilder builder) : IHostBuilder
    {
        private static readonly TimeSpan _timeToDispose = TimeSpan.FromMilliseconds(250);

        public IDictionary<object, object> Properties => builder.Properties;

        public IHost Build()
        {
            var host = builder.Build();
            SpinWait.SpinUntil(() => IsDisposed(host.Services), _timeToDispose);
            return host;
        }

        public IHostBuilder ConfigureHostConfiguration(Action<IConfigurationBuilder> configureDelegate) => builder.ConfigureHostConfiguration(configureDelegate);

        public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, IConfigurationBuilder> configureDelegate) => builder.ConfigureAppConfiguration(configureDelegate);

        public IHostBuilder ConfigureServices(Action<HostBuilderContext, IServiceCollection> configureDelegate) => builder.ConfigureServices(configureDelegate);

        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory)
            where TContainerBuilder : notnull => builder.UseServiceProviderFactory(factory);

        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, IServiceProviderFactory<TContainerBuilder>> factory)
            where TContainerBuilder : notnull => builder.UseServiceProviderFactory(factory);

        public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate) => builder.ConfigureContainer(configureDelegate);

        private static bool IsDisposed(IServiceProvider services)
        {
            try
            {
                _ = services.GetService<IHostApplicationLifetime>();
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    public sealed class WorkerOptions
    {
        public string? Name { get; set; }
    }

    public sealed class PollingService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public sealed class Worker(ConcurrentQueue<string> log, string name, Action? onDispose = null, Action? onStop = null) : IRestartableHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Enqueue($"start:{name}");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Enqueue($"stop:{name}");
            onStop?.Invoke();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            log.Enqueue($"dispose:{name}");
            onDispose?.Invoke();
        }
    }

    public sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(StartFailure);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class ServiceThatCannotBeCreated : IHostedService
    {
        public ServiceThatCannotBeCreated() => throw new InvalidOperationException(StartFailure);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
