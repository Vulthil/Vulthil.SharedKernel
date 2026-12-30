using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Hosting;
using Vulthil.Extensions.Testing;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.xUnit.Tests;

public sealed class PauseDuringResetTests : BaseUnitTestCase
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly EmptyContainerHost _containerHost = new();
    private readonly EventLog _log = new();
    private readonly PausingFactory _factory;

    public PauseDuringResetTests() => _factory = new PausingFactory(_containerHost, _log);

    protected override async ValueTask DisposeAsyncCore()
    {
        await _factory.DisposeAsync();
        await _containerHost.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task AServiceThatIsGivenByItsTypeIsReplacedByANewInstanceAroundTheReset()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _factory.Pause<Worker>();
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "dispose:1", "start:2"]);
    }

    [Fact]
    public async Task AServiceThatAFactoryDelegateCreatesIsGivenByTheTypeTheDelegateReturns()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService(provider => new Worker(provider.GetRequiredService<EventLog>()));
        _factory.Pause(type => type.Name == nameof(Worker));
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "dispose:1", "start:2"]);
    }

    [Fact]
    public async Task AServiceThatIsNotGivenRunsThroughTheReset()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "reset"]);
    }

    [Fact]
    public async Task ARegistrationThatForwardsToASingletonStartsTheSameInstanceAgain()
    {
        // Arrange
        _factory.AppServices = services => services
            .AddSingleton<Worker>()
            .AddHostedService(provider => provider.GetRequiredService<Worker>());
        _factory.Pause<Worker>();
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "start:1"]);
    }

    [Fact]
    public async Task TheRunningInstanceIsDisposedWithTheHost()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _factory.Pause<Worker>();
        _ = _factory.Services;

        // Act
        await _factory.DisposeAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "dispose:1"]);
    }

    [Fact]
    public async Task AnInstanceThatTheApplicationCreatedIsNotDisposed()
    {
        // Arrange
        using var worker = new Worker(_log);
        _factory.AppServices = services => services.AddSingleton<IHostedService>(worker);
        _factory.Pause<Worker>();
        _ = _factory.Services;

        // Act
        await _factory.DisposeAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1"]);
    }

    [Fact]
    public async Task ARestartableServiceThatIsGivenTooIsPausedOnce()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<RestartableWorker>();
        _factory.Pause<RestartableWorker>();
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "start:1"]);
    }

    [Fact]
    public async Task ATransientRestartableServiceIsPausedAndStartedAgainAroundTheReset()
    {
        // Arrange
        _factory.AppServices = services => services.AddTransient<IHostedService, RestartableWorker>();
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "start:1", "stop:1", "reset", "start:1"]);
    }

    [Fact]
    public async Task ATransientRestartableServiceIsPausedWhileANewerHostRuns()
    {
        // Arrange
        _factory.AppServices = services => services.AddTransient<IHostedService, RestartableWorker>();
        _ = _factory.Services;

        // Act
        await using (var newer = _factory.WithWebHostBuilder(_ => { }))
        {
            _ = newer.Services;
        }

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "start:2", "stop:2", "start:1"]);
    }

    [Fact]
    public async Task TwoCallsThatMatchTheSameServicePauseItOnce()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _factory.Pause<Worker>();
        _factory.Pause(type => type == typeof(Worker));
        _ = _factory.Services;

        // Act
        await _factory.ResetAsync();

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "reset", "dispose:1", "start:2"]);
    }

    [Fact]
    public async Task AServiceThatIsGivenIsPausedWhileANewerHostRuns()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _factory.Pause<Worker>();
        _ = _factory.Services;

        // Act
        await using (var newer = _factory.WithWebHostBuilder(_ => { }))
        {
            _ = newer.Services;
        }

        // Assert
        _log.Entries.ShouldBe(["start:1", "stop:1", "start:2", "stop:2", "dispose:1", "start:3", "dispose:2"], ignoreOrder: true);
    }

    [Fact]
    public void ACallThatMatchesNoServiceFailsTheHostStartAndNamesTheServices()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<Worker>();
        _factory.Pause<RestartableWorker>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldContain("PauseDuringReset");
        exception.Message.ShouldContain(typeof(Worker).ToString());
    }

    [Fact]
    public void AServiceWithLifecycleStepsFailsTheHostStart()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<LifecycleWorker>();
        _factory.Pause<LifecycleWorker>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => _factory.Services);

        // Assert
        exception.Message.ShouldContain(nameof(LifecycleWorker));
        exception.Message.ShouldContain(nameof(IHostedLifecycleService));
    }

    [Fact]
    public async Task APausedServiceThatFaultsStopsTheApplication()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<FaultyWorker>();
        _factory.Pause<FaultyWorker>();
        var stopping = StoppingOf(_factory.Services);

        // Act
        _log.Fault.SetResult();

        // Assert
        await Should.NotThrowAsync(() => stopping.WaitAsync(Patience, CancellationToken));
    }

    [Fact]
    public async Task APausedServiceThatFaultsLeavesAnApplicationRunningThatIgnoresFaults()
    {
        // Arrange
        _factory.AppServices = services => services
            .Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore)
            .AddHostedService<FaultyWorker>();
        _factory.Pause<FaultyWorker>();
        var stopping = StoppingOf(_factory.Services);

        // Act
        _log.Fault.SetResult();
        await _factory.ResetAsync();

        // Assert
        stopping.IsCompleted.ShouldBeFalse();
        _log.Entries.ShouldBe(["start:1", "reset", "start:2"]);
    }

    [Fact]
    public async Task AServiceThatThrowsWhenItIsPausedLeavesTheApplicationRunning()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<ThrowingOnStopWorker>();
        _factory.Pause<ThrowingOnStopWorker>();
        var stopping = StoppingOf(_factory.Services);

        // Act
        await _factory.ResetAsync();
        await _factory.ResetAsync();

        // Assert
        stopping.IsCompleted.ShouldBeFalse();
        _log.Entries.ShouldBe(["start:1", "reset", "start:2", "reset", "start:3"]);
    }

    [Fact]
    public async Task AFailedPauseNamesTheServiceThatIsPaused()
    {
        // Arrange
        _factory.AppServices = services => services.AddHostedService<UnstoppableWorker>();
        _factory.Pause<UnstoppableWorker>();
        _ = _factory.Services;

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(_factory.ResetAsync);

        // Assert
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldContain($"Stopping '{nameof(UnstoppableWorker)}'");
        _log.IsStoppable = true;
    }

    [Fact]
    public void PauseDuringResetNeedsAPredicate() =>
        Should.Throw<ArgumentNullException>(() => _factory.Pause(null!));

    private static Task StoppingOf(IServiceProvider services)
    {
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(stopping.SetResult);
        return stopping.Task;
    }

    public sealed class EmptyContainerHost : ContainerHost;

    public sealed class EventLog : IResettableTestState
    {
        private readonly ConcurrentQueue<string> _entries = new();
        private int _instances;

        public IReadOnlyCollection<string> Entries => _entries;

        public TaskCompletionSource Fault { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsStoppable { get; set; }

        public int NextInstance() => Interlocked.Increment(ref _instances);

        public void Add(string entry) => _entries.Enqueue(entry);

        public ValueTask ResetAsync(CancellationToken cancellationToken = default)
        {
            Add("reset");
            return ValueTask.CompletedTask;
        }
    }

    public sealed class PausingFactory(ContainerHost containerHost, EventLog log) : BaseWebApplicationFactory<PauseDuringResetTests>(containerHost)
    {
        public Action<IServiceCollection> AppServices { get; set; } = _ => { };

        public void Pause<THostedService>()
            where THostedService : class, IHostedService
            => PauseDuringReset<THostedService>();

        public void Pause(Func<Type, bool> predicate) => PauseDuringReset(predicate);

        protected override IHostBuilder CreateHostBuilder() => new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(log).AddSingleton<IResettableTestState>(log);
                AppServices(services);
            })
            .ConfigureWebHost(webHost => webHost.Configure(_ => { }));

        protected override void ConfigureCustomWebHost(IWebHostBuilder builder) => builder.UseContentRoot(AppContext.BaseDirectory);
    }

    public sealed class Worker(EventLog log) : IHostedService, IDisposable
    {
        private readonly int _instance = log.NextInstance();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add($"start:{_instance}");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add($"stop:{_instance}");
            return Task.CompletedTask;
        }

        public void Dispose() => log.Add($"dispose:{_instance}");
    }

    public sealed class RestartableWorker(EventLog log) : IRestartableHostedService
    {
        private readonly int _instance = log.NextInstance();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add($"start:{_instance}");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add($"stop:{_instance}");
            return Task.CompletedTask;
        }
    }

    public sealed class LifecycleWorker : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class FaultyWorker(EventLog log) : BackgroundService
    {
        public override Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add($"start:{log.NextInstance()}");
            return base.StartAsync(cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await log.Fault.Task.WaitAsync(stoppingToken);
            throw new InvalidOperationException("The worker is broken.");
        }
    }

    public sealed class ThrowingOnStopWorker(EventLog log) : BackgroundService
    {
        public override Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add($"start:{log.NextInstance()}");
            return base.StartAsync(cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new InvalidOperationException("The connection was closed.");
        }
    }

    public sealed class UnstoppableWorker(EventLog log) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            log.IsStoppable ? Task.CompletedTask : throw new InvalidOperationException("The worker does not stop.");
    }
}
