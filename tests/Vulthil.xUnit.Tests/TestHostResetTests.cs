using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Hosting;
using Vulthil.Extensions.Testing;

namespace Vulthil.xUnit.Tests;

public sealed class TestHostResetTests : BaseUnitTestCase
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly List<string> _log = [];
    private readonly Lazy<TestHostReset> _lazyTarget;

    private TestHostReset Target => _lazyTarget.Value;

    public TestHostResetTests()
    {
        _lazyTarget = new(() => new TestHostReset(_timeProvider));
    }

    private static ServiceProvider HostWith(params IHostedService[] services)
    {
        var collection = new ServiceCollection();
        foreach (var service in services)
        {
            collection.AddSingleton(service);
        }

        return collection.BuildServiceProvider();
    }

    public sealed class LifecycleService(ICollection<string> log) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => RecordAsync("stopping");

        public Task StopAsync(CancellationToken cancellationToken) => RecordAsync("stop");

        public Task StoppedAsync(CancellationToken cancellationToken) => RecordAsync("stopped");

        private Task RecordAsync(string step)
        {
            log.Add($"{step}:lifecycle");
            return Task.CompletedTask;
        }
    }

    public sealed class DisposableService(ICollection<string> log, string name, Action onFirstDispose) : IHostedService, IDisposable
    {
        private Action? _onFirstDispose = onFirstDispose;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
            log.Add($"dispose:{name}");
            Interlocked.Exchange(ref _onFirstDispose, null)?.Invoke();
        }
    }

    public sealed class AsyncDisposableService(ICollection<string> log, string name) : IHostedService, IDisposable, IAsyncDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => log.Add($"dispose:{name}");

        public ValueTask DisposeAsync()
        {
            log.Add($"disposeAsync:{name}");
            return ValueTask.CompletedTask;
        }
    }

    private static readonly Func<CancellationToken, Task> Throw = _ => throw new InvalidOperationException("boom");

    private Task ResetAsync(IServiceProvider host, IReadOnlyCollection<IResettableResource> resources, params IResettableTestState[] testStates) =>
        Target.ResetAsync(TestHostReset.RestartableServicesOf(host), resources, host, testStates);

    public sealed class RecordingService(
        ICollection<string> log,
        string name,
        Func<CancellationToken, Task>? onStop = null,
        Func<CancellationToken, Task>? onStart = null) : IRestartableHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add($"start:{name}");
            return onStart?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add($"stop:{name}");
            return onStop?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }
    }

    public sealed class PlainService(ICollection<string> log) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Add("start:plain");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add("stop:plain");
            return Task.CompletedTask;
        }
    }

    public sealed class RecordingResource(
        ICollection<string> log, string name, Func<CancellationToken, Task>? onReset = null) : IResettableResource
    {
        public CancellationToken ResetToken { get; private set; }

        public ValueTask ResetAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            log.Add($"reset:{name}");
            ResetToken = cancellationToken;
            return onReset is null ? ValueTask.CompletedTask : new ValueTask(onReset(cancellationToken));
        }
    }

    internal sealed class TimeLimitedResource(TimeSpan resetTimeout, Func<CancellationToken, Task> onReset) : IResettableResource, IHasResetTimeout
    {
        public TimeSpan? ResetTimeout => resetTimeout;

        public ValueTask ResetAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default) =>
            new(onReset(cancellationToken));
    }

    public sealed class RecordingTestState(
        ICollection<string> log, string name, Func<CancellationToken, Task>? onReset = null) : IResettableTestState
    {
        public CancellationToken ResetToken { get; private set; }

        public ValueTask ResetAsync(CancellationToken cancellationToken = default)
        {
            log.Add($"reset:{name}");
            ResetToken = cancellationToken;
            return onReset is null ? ValueTask.CompletedTask : new ValueTask(onReset(cancellationToken));
        }
    }

    [Fact]
    public async Task ResetStopsEveryServiceBeforeResettingAndRestartsThemAfterwards()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"), new RecordingService(_log, "b"));

        // Act
        await ResetAsync(host, [new RecordingResource(_log, "db")]);

        // Assert
        _log.ShouldBe(["stop:a", "stop:b", "reset:db", "start:a", "start:b"]);
    }

    [Fact]
    public async Task AServiceThatIsNotRestartableIsLeftAlone()
    {
        // Arrange
        await using var host = HostWith(new PlainService(_log), new RecordingService(_log, "a"));

        // Act
        await ResetAsync(host, []);

        // Assert
        _log.ShouldBe(["stop:a", "start:a"]);
    }

    [Fact]
    public async Task AFailingStopStillResetsTheResourcesAndRestartsOnlyTheServicesThatStopped()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a", onStop: Throw), new RecordingService(_log, "b"));

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(() => ResetAsync(host, [new RecordingResource(_log, "db")]));

        // Assert
        _log.ShouldBe(["stop:a", "stop:b", "reset:db", "start:b"]);
        var failure = exception.InnerExceptions.ShouldHaveSingleItem();
        failure.Message.ShouldContain("Stopping");
        failure.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("boom");
    }

    [Fact]
    public async Task AFailingRestartStillRestartsTheOtherServicesAndReportsTheFailure()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a", onStart: Throw), new RecordingService(_log, "b"));

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(() => ResetAsync(host, []));

        // Assert
        _log.ShouldBe(["stop:a", "stop:b", "start:a", "start:b"]);
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldContain("Restarting");
    }

    [Fact]
    public async Task AFailingResourceResetDoesNotSkipTheOtherResourcesOrTheRestarts()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));
        IResettableResource[] resources =
        [
            new RecordingResource(_log, "broken", _ => Task.FromException(new InvalidOperationException("dirty"))),
            new RecordingResource(_log, "db"),
        ];

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(() => ResetAsync(host, resources));

        // Assert
        _log.ShouldContain("reset:broken");
        _log.ShouldContain("reset:db");
        _log[^1].ShouldBe("start:a");
        var failure = exception.InnerExceptions.ShouldHaveSingleItem();
        failure.Message.ShouldContain("Resetting");
        failure.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("dirty");
    }

    [Fact]
    public async Task ResetResetsTheTestStatesWhileTheServicesAreStopped()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));

        // Act
        await ResetAsync(host, [new RecordingResource(_log, "db")], new RecordingTestState(_log, "harness"));

        // Assert
        _log.ShouldBe(["stop:a", "reset:db", "reset:harness", "start:a"]);
    }

    [Fact]
    public async Task AFailingTestStateResetIsReportedAndTheServicesStillRestart()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));

        // Act
        var exception = await Should.ThrowAsync<AggregateException>(() => ResetAsync(host, [], new RecordingTestState(_log, "broken", Throw)));

        // Assert
        _log.ShouldBe(["stop:a", "reset:broken", "start:a"]);
        var failure = exception.InnerExceptions.ShouldHaveSingleItem();
        failure.Message.ShouldBe($"Resetting '{nameof(RecordingTestState)}' failed.");
        failure.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("boom");
    }

    [Fact]
    public async Task AResourceResetThatNeverCompletesIsAbandonedAtTheStepTimeoutAndTheServicesRestart()
    {
        // Arrange
        var neverResets = new TaskCompletionSource();
        await using var host = HostWith(new RecordingService(_log, "a"));
        IResettableResource[] resources =
        [
            new RecordingResource(_log, "stuck", _ => neverResets.Task),
            new RecordingResource(_log, "db"),
        ];

        // Act
        var reset = ResetAsync(host, resources);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:a", "reset:stuck", "reset:db", "start:a"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>()
            .Message.ShouldContain($"Resetting '{nameof(RecordingResource)}'");
    }

    [Fact]
    public async Task AResourceResetThatHonoursItsTokenIsCancelledAtTheStepTimeout()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));
        var slowResource = new RecordingResource(_log, "slow", token => Task.Delay(Timeout.InfiniteTimeSpan, token));

        // Act
        var reset = ResetAsync(host, [slowResource]);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:a", "reset:slow", "start:a"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>();
        slowResource.ResetToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task AResourceWithALongerTimeLimitCanStillFinishAfterTheStepTimeout()
    {
        // Arrange
        var resets = new TaskCompletionSource();
        await using var host = HostWith(new RecordingService(_log, "a"));
        var slowResource = new TimeLimitedResource(TimeSpan.FromMinutes(2), _ => resets.Task);

        // Act
        var reset = ResetAsync(host, [slowResource]);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        resets.SetResult();
        await reset;

        // Assert
        _log.ShouldBe(["stop:a", "start:a"]);
    }

    [Fact]
    public async Task AResourceWithATimeLimitIsAbandonedAtThatLimit()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));
        var slowResource = new TimeLimitedResource(TimeSpan.FromMinutes(2), token => Task.Delay(Timeout.InfiniteTimeSpan, token));

        // Act
        var reset = ResetAsync(host, [slowResource]);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:a", "start:a"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>()
            .Message.ShouldBe($"Resetting '{nameof(TimeLimitedResource)}' did not complete within 120 seconds.");
    }

    [Fact]
    public async Task ATestStateResetThatHonoursItsTokenIsCancelledAtTheStepTimeout()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "a"));
        var slowState = new RecordingTestState(_log, "slow", token => Task.Delay(Timeout.InfiniteTimeSpan, token));

        // Act
        var reset = ResetAsync(host, [], slowState);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:a", "reset:slow", "start:a"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>();
        slowState.ResetToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task AStopThatIgnoresItsTokenIsAbandonedAtTheStepTimeoutAndTheResetMovesOn()
    {
        // Arrange
        var neverStops = new TaskCompletionSource();
        await using var host = HostWith(new RecordingService(_log, "stuck", onStop: _ => neverStops.Task), new RecordingService(_log, "b"));

        // Act
        var reset = ResetAsync(host, [new RecordingResource(_log, "db")]);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:stuck", "stop:b", "reset:db", "start:b"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>().Message.ShouldContain("Stopping");
    }

    [Fact]
    public async Task AStopThatHonoursItsTokenIsCancelledAtTheStepTimeout()
    {
        // Arrange
        await using var host = HostWith(new RecordingService(_log, "slow", onStop: token => Task.Delay(Timeout.InfiniteTimeSpan, token)));

        // Act
        var reset = ResetAsync(host, []);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        var exception = await Should.ThrowAsync<AggregateException>(() => reset);

        // Assert
        _log.ShouldBe(["stop:slow"]);
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task AHostWithoutRestartableServicesOrResourcesResetsWithoutError()
    {
        // Arrange
        await using var host = HostWith();

        // Act & Assert
        await Should.NotThrowAsync(() => ResetAsync(host, []));
    }

    [Fact]
    public async Task AStopAfterAFailedStartThatNeverCompletesIsAbandonedAtTheStepTimeoutAndTheOtherServicesStop()
    {
        // Arrange
        var stopCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new RecordingService(_log, "stuck", onStop: _ =>
        {
            stopCalled.SetResult();
            return new TaskCompletionSource().Task;
        });
        var failing = new RecordingService(_log, "failing", onStop: Throw);

        // Act
        var stop = Target.StopAfterFailedStartAsync([stuck, failing, new PlainService(_log)]);
        await stopCalled.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        var stoppedBeforeTheTimeout = stop.IsCompleted;
        _timeProvider.Advance(TestHostReset.StepTimeout);
        await stop.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

        // Assert
        stoppedBeforeTheTimeout.ShouldBeFalse();
        _log.ShouldBe(["stop:stuck", "stop:failing", "stop:plain"]);
    }

    [Fact]
    public async Task AStopAfterAFailedStartThatBlocksItsThreadIsAbandonedAtTheStepTimeout()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        var stopCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new RecordingService(_log, "blocking", onStop: _ =>
        {
            stopCalled.SetResult();
            release.Wait(CancellationToken);
            return Task.CompletedTask;
        });

        // Act
        var stop = Target.StopAfterFailedStartAsync([blocking, new PlainService(_log)]);
        await stopCalled.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        await stop.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        release.Set();

        // Assert
        _log.ShouldBe(["stop:blocking", "stop:plain"]);
    }

    [Fact]
    public async Task AStopAfterAFailedStartRunsEveryStopStepOfALifecycleService()
    {
        // Act
        await Target.StopAfterFailedStartAsync([new LifecycleService(_log)]);

        // Assert
        _log.ShouldBe(["stopping:lifecycle", "stop:lifecycle", "stopped:lifecycle"]);
    }

    [Fact]
    public async Task ADisposalAfterAFailedDisposalThatBlocksOrFailsDoesNotKeepTheOtherServicesFromTheirDisposal()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocking = new DisposableService(_log, "blocking", onFirstDispose: () =>
        {
            disposeCalled.SetResult();
            release.Wait(CancellationToken);
        });
        using var failing = new DisposableService(_log, "failing", onFirstDispose: () => throw new InvalidOperationException("boom"));
        await using var asyncDisposable = new AsyncDisposableService(_log, "async");

        // Act
        var disposal = Target.DisposeAfterFailedDisposalAsync([blocking, failing, new PlainService(_log), asyncDisposable]);
        await disposeCalled.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        _timeProvider.Advance(TestHostReset.StepTimeout);
        await disposal.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        release.Set();

        // Assert
        _log.ShouldBe(["dispose:blocking", "dispose:failing", "disposeAsync:async"]);
    }
}
