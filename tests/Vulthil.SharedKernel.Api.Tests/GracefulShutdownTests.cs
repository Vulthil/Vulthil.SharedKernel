using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class GracefulShutdownTests : BaseUnitTestCase
{
    private const string KubernetesServiceHostKey = "KUBERNETES_SERVICE_HOST";

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TimerAwareFakeTimeProvider _time = new();
    private readonly StopRecorder _recorder = new();

    [Fact]
    public async Task AStopThroughTheApplicationLifetimeKeepsTheServicesRunningForTheDelay()
    {
        // Arrange
        using var host = await StartHostAsync(Delay);

        // Act
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var stop = host.StopAsync(CancellationToken);
        await _time.TimerCreated.WaitAsync(Patience, CancellationToken);
        _time.Advance(Delay - TimeSpan.FromTicks(1));
        var stoppedBeforeTheDelay = _recorder.Stopped.IsCompleted;
        _time.Advance(TimeSpan.FromTicks(1));
        await stop.WaitAsync(Patience, CancellationToken);

        // Assert
        stoppedBeforeTheDelay.ShouldBeFalse();
        _recorder.Stopped.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ADirectStopFromCodeThatOwnsTheHostDoesNotWait()
    {
        // Arrange
        using var host = await StartHostAsync(Delay);

        // Act
        await host.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        _recorder.Stopped.IsCompleted.ShouldBeTrue();
        _time.TimerCreated.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task AStopThroughTheApplicationLifetimeDoesNotWaitWithoutADelay()
    {
        // Arrange
        using var host = await StartHostAsync(delay: null);

        // Act
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await host.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        _recorder.Stopped.IsCompleted.ShouldBeTrue();
        _time.TimerCreated.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task TheShutdownTimeoutEndsTheWait()
    {
        // Arrange
        using var host = await StartHostAsync(
            TimeSpan.FromHours(1),
            builder => builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(100)));

        // Act
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await host.StopAsync(CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        _time.TimerCreated.IsCompleted.ShouldBeTrue();
        _recorder.Stopped.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task TheReadinessCheckFailsFromTheMomentTheHostStartsToStop()
    {
        // Arrange
        using var host = await StartHostAsync(Delay);
        var healthChecks = host.Services.GetRequiredService<HealthCheckService>();
        var beforeTheStop = await CheckReadinessAsync(healthChecks);

        // Act
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var stop = host.StopAsync(CancellationToken);
        await _time.TimerCreated.WaitAsync(Patience, CancellationToken);
        var duringTheDelay = await CheckReadinessAsync(healthChecks);
        _time.Advance(Delay);
        await stop.WaitAsync(Patience, CancellationToken);

        // Assert
        beforeTheStop.ShouldBe(HealthStatus.Healthy);
        duringTheDelay.ShouldBe(HealthStatus.Unhealthy);
    }

    [Theory]
    [InlineData("10.0.0.1", 10)]
    [InlineData(null, 0)]
    public void TheDelayDefaultsToTenSecondsInKubernetesAndToZeroElsewhere(string? kubernetesServiceHost, int expectedSeconds)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[KubernetesServiceHostKey] = kubernetesServiceHost;
        builder.Services.AddGracefulShutdown();

        // Act
        using var host = builder.Build();

        // Assert
        DelayOf(host).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void AConfiguredDelayReplacesTheKubernetesDefault()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[KubernetesServiceHostKey] = "10.0.0.1";
        builder.Configuration[$"{GracefulShutdownOptions.SectionName}:Delay"] = "00:00:30";
        builder.Services.AddGracefulShutdown();

        // Act
        using var host = builder.Build();

        // Assert
        DelayOf(host).ShouldBe(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ADelaySetInCodeOverridesTheConfiguredDelay()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"{GracefulShutdownOptions.SectionName}:Delay"] = "00:00:30";
        builder.Services.AddGracefulShutdown(options => options.Delay = TimeSpan.FromSeconds(5));

        // Act
        using var host = builder.Build();

        // Assert
        DelayOf(host).ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void CallingItAgainKeepsOneGracefulShutdownAndOneHealthCheckAndAppliesTheLaterConfiguration()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

        // Act
        builder.Services.AddGracefulShutdown(options => options.Delay = TimeSpan.FromSeconds(1));
        builder.Services.AddGracefulShutdown(options => options.Delay = TimeSpan.FromSeconds(2));
        using var host = builder.Build();

        // Assert
        host.Services.GetServices<IHostedService>()
            .Where(service => service.GetType().Assembly == typeof(GracefulShutdownOptions).Assembly)
            .ShouldHaveSingleItem();
        host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .ShouldHaveSingleItem().Name.ShouldBe(DependencyInjection.GracefulShutdownHealthCheckName);
        DelayOf(host).ShouldBe(TimeSpan.FromSeconds(2));
    }

    private static TimeSpan? DelayOf(IHost host) =>
        host.Services.GetRequiredService<IOptions<GracefulShutdownOptions>>().Value.Delay;

    private static async Task<HealthStatus> CheckReadinessAsync(HealthCheckService healthChecks)
    {
        var report = await healthChecks.CheckHealthAsync(registration => registration.Tags.Contains("ready"), CancellationToken);
        return report.Entries[DependencyInjection.GracefulShutdownHealthCheckName].Status;
    }

    private async Task<IHost> StartHostAsync(TimeSpan? delay, Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddHostedService(_ => _recorder);
        builder.Services.AddGracefulShutdown(options => options.Delay = delay);
        configure?.Invoke(builder);

        var host = builder.Build();
        await host.StartAsync(CancellationToken);
        return host;
    }

    private sealed class StopRecorder : IHostedService
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Stopped => _stopped.Task;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopped.TrySetResult();
            return Task.CompletedTask;
        }
    }

    // Reports when the graceful shutdown starts its wait: advancing the clock before the wait exists would leave the wait pending.
    private sealed class TimerAwareFakeTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }
}
