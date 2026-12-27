using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Outbox.Tests;

public sealed class OutboxEngineServiceCollectionExtensionsTests : BaseUnitTestCase
{
    [Fact]
    public void MaxPollingIntervalLessThanPollingIntervalFailsValidationAtStartup()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o =>
        {
            o.PollingInterval = TimeSpan.FromSeconds(100);
            o.MaxPollingInterval = TimeSpan.FromSeconds(1);
        });
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Fact]
    public void MaxPollingIntervalEqualToPollingIntervalPassesValidation()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o =>
        {
            o.PollingInterval = TimeSpan.FromSeconds(5);
            o.MaxPollingInterval = TimeSpan.FromSeconds(5);
        });
        using var provider = services.BuildServiceProvider();

        // Act
        var options = provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value;

        // Assert
        options.MaxPollingInterval.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void TheEngineRegistersOneDeadLetterReplayerThatASingletonServiceCanUse()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOutboxEngine();
        services.AddOutboxEngine();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Act
        var replayers = provider.GetServices<IOutboxDeadLetterReplayer>();

        // Assert
        replayers.ShouldHaveSingleItem();
    }

    [Fact]
    public void SingleOutboxStoreRegistrationIsUnaffected()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine();

        // Act
        var exception = Record.Exception(() => services.AddScoped<IOutboxStore, FakeOutboxStore<OutboxRelayCycle>>());

        // Assert
        exception.ShouldBeNull();
        services.ShouldContain(descriptor => descriptor.ServiceType == typeof(IOutboxStore) && descriptor.ImplementationType == typeof(FakeOutboxStore<OutboxRelayCycle>));
    }

    [Fact]
    public void SecondOutboxStoreRegistrationThrowsDescriptiveError()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine();
        services.AddScoped<IOutboxStore, FakeOutboxStore<OutboxRelayCycle>>();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => services.AddOutboxEngine());

        // Assert
        exception.Message.ShouldContain(nameof(OutboxRelayCycle));
        exception.Message.ShouldContain("one outbox-enabled DbContext");
        exception.Message.ShouldContain("IOutboxStore");
    }

    [Fact]
    public void CallingAddOutboxEngineTwiceDoesNotDuplicateHostedServices()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine();

        // Act
        services.AddOutboxEngine();

        // Assert
        services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(OutboxBackgroundService)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(OutboxRelayCycle)).ShouldBe(1);
    }

    [Fact]
    public void EnableMetricsRegistersTheMeterProviderService()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.EnableMetrics = true);

        // Assert
        services.ShouldContain(descriptor => descriptor.ServiceType == typeof(MeterProvider));
    }

    [Fact]
    public void EnableMetricsDisabledSkipsMeterProviderRegistration()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.EnableMetrics = false);

        // Assert
        services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(MeterProvider));
    }

    [Fact]
    public void EnableTracingRegistersTheTracerProviderService()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.EnableTracing = true);

        // Assert
        services.ShouldContain(descriptor => descriptor.ServiceType == typeof(TracerProvider));
    }

    [Fact]
    public void EnableTracingDisabledSkipsTracerProviderRegistration()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.EnableTracing = false);

        // Assert
        services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(TracerProvider));
    }

    [Fact]
    public void RetentionEnabledRegistersTheRetentionBackgroundService()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.Retention.Enabled = true);

        // Assert
        services.ShouldContain(descriptor => IsOutboxRetentionSweep(descriptor));
    }

    [Fact]
    public void RetentionDisabledDoesNotRegisterTheRetentionBackgroundService()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddOutboxEngine(o => o.Retention.Enabled = false);

        // Assert
        services.ShouldNotContain(descriptor => IsOutboxRetentionSweep(descriptor));
    }

    [Fact]
    public async Task TheRetentionSweepDeletesThroughTheRegisteredOutboxStoreWithTheConfiguredCutoffs()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var retentionPeriod = TimeSpan.FromDays(3);
        var deadLetterRetentionPeriod = TimeSpan.FromDays(30);
        var store = new RecordingRetentionStore();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        services.AddOutboxEngine(o =>
        {
            o.EnableTracing = false;
            o.EnableMetrics = false;
            o.Retention.Enabled = true;
            o.Retention.RetentionPeriod = retentionPeriod;
            o.Retention.DeadLetterRetentionPeriod = deadLetterRetentionPeriod;
        });
        services.AddScoped<IOutboxStore>(_ => store);
        await using var provider = services.BuildServiceProvider();
        var sweep = (IHostedService)services.Single(IsOutboxRetentionSweep).ImplementationFactory!(provider);

        // Act
        await sweep.StartAsync(CancellationToken);
        await store.FirstDelete.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
        await sweep.StopAsync(CancellationToken);

        // Assert
        store.ObservedCutoffs.ShouldHaveSingleItem().ShouldBe((now - retentionPeriod, now - deadLetterRetentionPeriod));
    }

    /// <summary>
    /// The sweep's hosted service type lives in Vulthil.Extensions.Retention and is internal there, so it is recognised
    /// by the shape of its factory registration: a hosted service built for the outbox's sweep target.
    /// </summary>
    private static bool IsOutboxRetentionSweep(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService)
        && descriptor.ImplementationFactory?.GetType().GenericTypeArguments is [_, { IsGenericType: true } sweepType]
        && sweepType.GetGenericArguments()[0] == typeof(OutboxRetentionSweepTarget);

    private sealed class RecordingRetentionStore : IOutboxStore, IOutboxRetentionStore
    {
        private readonly TaskCompletionSource _firstDelete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(DateTimeOffset Processed, DateTimeOffset DeadLettered)> _observedCutoffs = [];

        public Task FirstDelete => _firstDelete.Task;

        public IReadOnlyList<(DateTimeOffset Processed, DateTimeOffset DeadLettered)> ObservedCutoffs => _observedCutoffs;

        public bool IsInTransaction => false;

        public void AddOutboxMessage(OutboxMessage message)
        {
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<TResult> RunRelayUnitAsync<TResult>(Func<IOutboxRelayUnit, CancellationToken, Task<TResult>> unit, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store backs registration tests and never relays.");

        public Task<int> DeleteProcessedAsync(DateTimeOffset processedOlderThanUtc, DateTimeOffset deadLetteredOlderThanUtc, int batchSize, CancellationToken cancellationToken)
        {
            _observedCutoffs.Add((processedOlderThanUtc, deadLetteredOlderThanUtc));
            _firstDelete.TrySetResult();
            return Task.FromResult(0);
        }
    }

    [Fact]
    public void RetentionEnabledWithAZeroRetentionPeriodFailsValidationAtStartup()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o =>
        {
            o.Retention.Enabled = true;
            o.Retention.RetentionPeriod = TimeSpan.Zero;
        });
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Fact]
    public void RetentionEnabledWithAZeroDeadLetterRetentionPeriodFailsValidationAtStartup()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o =>
        {
            o.Retention.Enabled = true;
            o.Retention.DeadLetterRetentionPeriod = TimeSpan.Zero;
        });
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value)
            .Message.ShouldContain("DeadLetterRetentionPeriod");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(100_001)]
    public void PollingIntervalOutsideOneToOneHundredSecondsFailsValidationAtStartup(int milliseconds)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o => o.PollingInterval = TimeSpan.FromMilliseconds(milliseconds));
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(300_001)]
    public void MaxPollingIntervalOutsideOneToThreeHundredSecondsFailsValidationAtStartup(int milliseconds)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o =>
        {
            o.PollingInterval = TimeSpan.FromSeconds(1);
            o.MaxPollingInterval = TimeSpan.FromMilliseconds(milliseconds);
        });
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Fact]
    public void ZeroBatchSizeFailsValidationAtStartup()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o => o.BatchSize = 0);
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Fact]
    public void ZeroMaxRetriesFailsValidationAtStartup()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o => o.MaxRetries = 0);
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void MaxDegreeOfParallelismOutsideOneToOneHundredFailsValidationAtStartup(int value)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine(o => o.MaxDegreeOfParallelism = value);
        using var provider = services.BuildServiceProvider();

        // Act & Assert
        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value);
    }

    [Fact]
    public void DefaultOptionsPassValidation()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOutboxEngine();
        using var provider = services.BuildServiceProvider();

        // Act
        var options = provider.GetRequiredService<IOptions<OutboxProcessingOptions>>().Value;

        // Assert
        options.ShouldNotBeNull();
    }

    private sealed class FakeOutboxStore<TContext> : IOutboxStore
    {
        public Type ContextType { get; } = typeof(TContext);

        public bool IsInTransaction => false;

        public void AddOutboxMessage(OutboxMessage message)
        {
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<TResult> RunRelayUnitAsync<TResult>(Func<IOutboxRelayUnit, CancellationToken, Task<TResult>> unit, CancellationToken cancellationToken) =>
            throw new NotSupportedException("This store backs registration tests and never relays.");
    }
}
