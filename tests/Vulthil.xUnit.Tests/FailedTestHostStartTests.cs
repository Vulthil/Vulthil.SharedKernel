using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Hosting;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.xUnit.Tests;

public sealed class FailedTestHostStartTests : BaseUnitTestCase
{
    private const string StartFailure = "The service does not start.";
    private const string DisposeFailure = "The service does not dispose.";

    private readonly EmptyContainerHost _containerHost = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly GenericHostFactory _factory;

    public FailedTestHostStartTests() => _factory = new GenericHostFactory(_containerHost);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _factory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADerivedHostThatFailsToStartIsDisposedAndTheSharedHostRunsAgain(bool failsToDispose)
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService(_ => new Worker(_log, "shared"));
        _ = _factory.Services;
        await using var derived = _factory.WithWebHostBuilder(_ => { });
        _factory.AppServices = services => services
            .AddHostedService(_ => new Worker(_log, "derived", onDispose: failsToDispose ? FailToDispose : null))
            .AddHostedService(_ => new FailingService());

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
    public async Task TheFactoryBuildsANewHostAfterItsHostFailedToStart()
    {
        // Arrange
        _factory.AppServices = services => services
            .AddHostedService(_ => new Worker(_log, "failed"))
            .AddHostedService(_ => new FailingService());
        Should.Throw<InvalidOperationException>(() => _factory.Services).Message.ShouldBe(StartFailure);
        _factory.AppServices = services => services.AddHostedService(_ => new Worker(_log, "next"));

        // Act
        _ = _factory.Services;
        await _factory.ResetAsync();

        // Assert
        _log.ShouldBe(["start:failed", "stop:failed", "dispose:failed", "start:next", "stop:next", "start:next"]);
    }

    [Fact]
    public void AFailedDisposeDoesNotHideTheStartFailure()
    {
        // Arrange
        _factory.AppServices = services => services
            .AddHostedService(_ => new Worker(_log, "broken", onDispose: FailToDispose))
            .AddHostedService(_ => new FailingService());

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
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
    public void AFailedStopDoesNotHideTheStartFailureAndTheOtherServicesStop()
    {
        // Arrange
        _factory.AppServices = services => services
            .AddSingleton<IHostedService>(_ => new Worker(_log, "first"))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "broken", onStop: () => throw new InvalidOperationException("The service does not stop.")))
            .AddHostedService<FailingService>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
        _log.ShouldBe(["start:first", "start:broken", "stop:broken", "stop:first", "dispose:broken", "dispose:first"]);
    }

    [Fact]
    public void ABackgroundServiceThatStartedConcurrentlyDoesNotRunOnAfterAFailedStart()
    {
        // Arrange
        using var pollingService = new PollingService();
        _factory.AppServices = services => services
            .Configure<HostOptions>(options => options.ServicesStartConcurrently = true)
            .AddHostedService(_ => pollingService)
            .AddSingleton<IHostedService>(_ => new Worker(_log, "broken", onDispose: FailToDispose))
            .AddHostedService<FailingService>();

        // Act
        Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        pollingService.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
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

    [Fact]
    public async Task AHostWithATransientHostedServiceRunsAsUsual()
    {
        // Arrange
        var createdServices = 0;
        _factory.AppServices = services => services
            .AddSingleton<IHostedService>(_ => new Worker(_log, "first"))
            .AddTransient<IHostedService>(_ => new Worker(_log, $"transient{++createdServices}"))
            .AddSingleton<IHostedService>(_ => new Worker(_log, "last"));
        _ = _factory.Services;

        // Act
        await _factory.DisposeAsync();

        // Assert
        createdServices.ShouldBe(1);
        _log.ShouldBe([
            "start:first", "start:transient1", "start:last",
            "stop:last", "stop:transient1", "stop:first",
            "dispose:last", "dispose:transient1", "dispose:first"]);
    }

    [Fact]
    public void AScopedHostedServiceStopsAfterAFailedStart()
    {
        // Arrange
        var createdServices = 0;
        _factory.AppServices = services => services
            .AddScoped<IHostedService>(_ => new Worker(_log, $"scoped{++createdServices}"))
            .AddHostedService<FailingService>();

        // Act
        Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        _log.ShouldBe(["start:scoped1", "stop:scoped1", "dispose:scoped1"]);
    }

    [Fact]
    public void AHostedServiceThatCannotBeCreatedIsNotCreatedAgain()
    {
        // Arrange
        var createdServices = 0;
        _factory.AppServices = services => services
            .AddSingleton<IHostedService>(_ => new Worker(_log, "broken", onDispose: FailToDispose))
            .AddSingleton<IHostedService>(_ =>
            {
                createdServices++;
                throw new InvalidOperationException(StartFailure);
            });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldBe(StartFailure);
        createdServices.ShouldBe(1);
        _log.ShouldBe(["dispose:broken"]);
    }

    private static void FailToDispose() => throw new InvalidOperationException(DisposeFailure);

    public sealed class EmptyContainerHost : ContainerHost;

    public sealed class GenericHostFactory(ContainerHost containerHost) : BaseWebApplicationFactory<FailedTestHostStartTests>(containerHost)
    {
        public Action<IServiceCollection> AppServices { get; set; } = _ => { };

        protected override IHostBuilder CreateHostBuilder() => new HostBuilder()
            .ConfigureServices(services => AppServices(services))
            .ConfigureWebHost(webHost => webHost.Configure(_ => { }));

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.UseContentRoot(AppContext.BaseDirectory);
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
}
