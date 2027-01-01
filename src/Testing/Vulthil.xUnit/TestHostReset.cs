using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Extensions.Hosting;
using Vulthil.Extensions.Testing;

namespace Vulthil.xUnit;

/// <summary>
/// Stops and starts the <see cref="IRestartableHostedService"/>s of test hosts, and resets a test host between tests:
/// stops the given services, resets the given resources and test states, then restarts exactly the services it
/// stopped. Each step runs on its own <see cref="StepTimeout"/>-bounded token, never the test's — a test that timed out
/// must still leave a clean fixture behind for the next one. A failing step never skips the remaining steps, so a
/// healthy service is always restarted and a database is reset even when a service misbehaves; every failure is
/// reported together, naming the offending service, resource or test state.
/// </summary>
/// <param name="timeProvider">The clock the per-step timeouts run on.</param>
internal sealed class TestHostReset(TimeProvider timeProvider)
{
    /// <summary>The bound on each stop, reset and restart step.</summary>
    internal static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);

    private const string FailedResetMessage = "Resetting the test host after the test failed; every remaining step still ran.";

    /// <summary>
    /// Returns the restartable hosted services that the host of <paramref name="hostServices"/> runs.
    /// </summary>
    /// <remarks>
    /// The tracker of the host knows them. The service provider would create a new service for a transient registration,
    /// and the one that runs would never stop. A host that <see cref="HostTrackingBuilder"/> did not build has no tracker.
    /// </remarks>
    /// <param name="hostServices">The root service provider of a test host.</param>
    /// <returns>The host's restartable hosted services, in registration order.</returns>
    public static IReadOnlyList<IRestartableHostedService> RestartableServicesOf(IServiceProvider hostServices)
    {
        var tracker = hostServices.GetService<HostedServiceTracker>();
        tracker?.ReadServices(hostServices);
        return [.. (tracker?.Services ?? hostServices.GetServices<IHostedService>()).OfType<IRestartableHostedService>()];
    }

    /// <summary>
    /// Runs the stop, reset, restart sequence. The resources and the test states are reset in parallel.
    /// </summary>
    /// <param name="services">The services to pause while the resources and the test states are reset.</param>
    /// <param name="resources">The resources to reset while the services are paused.</param>
    /// <param name="resourceServices">The service provider the resources resolve application services from.</param>
    /// <param name="testStates">The test states to reset while the services are paused.</param>
    /// <returns>A task that completes when every step has run.</returns>
    /// <exception cref="AggregateException">One or more steps failed or timed out; every other step still ran.</exception>
    public async Task ResetAsync(
        IReadOnlyCollection<IRestartableHostedService> services,
        IReadOnlyCollection<IResettableResource> resources,
        IServiceProvider resourceServices,
        IReadOnlyCollection<IResettableTestState> testStates)
    {
        var failures = new List<Exception>();
        var stoppedServices = await StopAsync(services, failures).ConfigureAwait(false);

        var resetSteps = resources
            .Select(resource => RunStepAsync(token => resource.ResetAsync(resourceServices, token).AsTask(), $"Resetting '{resource.GetType().Name}'", (resource as IHasResetTimeout)?.ResetTimeout))
            .Concat(ResetSteps(testStates));
        var resetFailures = await Task.WhenAll(resetSteps).ConfigureAwait(false);
        failures.AddRange(resetFailures.OfType<Exception>());

        await StartAsync(stoppedServices, failures).ConfigureAwait(false);

        ThrowIfFailed(failures, FailedResetMessage);
    }

    /// <summary>
    /// Resets test states in parallel when no test host runs, so there is no service to pause.
    /// </summary>
    /// <param name="testStates">The test states to reset.</param>
    /// <returns>A task that completes when every test state is reset.</returns>
    /// <exception cref="AggregateException">One or more resets failed or timed out; every other one still ran.</exception>
    public async Task ResetAsync(IReadOnlyCollection<IResettableTestState> testStates)
    {
        var failures = await Task.WhenAll(ResetSteps(testStates)).ConfigureAwait(false);
        ThrowIfFailed([.. failures.OfType<Exception>()], FailedResetMessage);
    }

    /// <summary>
    /// Stops every service in turn and returns the services that stopped; a stop that fails or times out is added to
    /// <paramref name="failures"/> and the next service is still stopped.
    /// </summary>
    /// <param name="services">The services to stop.</param>
    /// <param name="failures">Collects the failed and timed-out stops.</param>
    /// <returns>The services that stopped, in the order they stopped.</returns>
    public async Task<IReadOnlyList<IRestartableHostedService>> StopAsync(IEnumerable<IRestartableHostedService> services, List<Exception> failures)
    {
        var stoppedServices = new List<IRestartableHostedService>();
        foreach (var service in services)
        {
            if (await RunStepAsync(service.StopAsync, $"Stopping '{NameOf(service)}'").ConfigureAwait(false) is { } failure)
            {
                failures.Add(failure);
            }
            else
            {
                stoppedServices.Add(service);
            }
        }

        return stoppedServices;
    }

    /// <summary>
    /// Starts every service in turn; a start that fails or times out is added to <paramref name="failures"/> and the
    /// next service is still started.
    /// </summary>
    /// <param name="services">The services to start.</param>
    /// <param name="failures">Collects the failed and timed-out starts.</param>
    /// <returns>A task that completes when every service has been started.</returns>
    public async Task StartAsync(IEnumerable<IRestartableHostedService> services, List<Exception> failures)
    {
        foreach (var service in services)
        {
            if (await RunStepAsync(service.StartAsync, $"Restarting '{NameOf(service)}'").ConfigureAwait(false) is { } failure)
            {
                failures.Add(failure);
            }
        }
    }

    /// <summary>
    /// Stops every service in turn after the start of their host failed. A stop that fails or times out is ignored,
    /// because the start failure is the one that the test must show, and the next service is still stopped.
    /// </summary>
    /// <param name="services">The services to stop.</param>
    /// <returns>A task that completes when every stop has run.</returns>
    public Task StopAfterFailedStartAsync(IEnumerable<IHostedService> services) =>
        CleanUpAsync(services.SelectMany<IHostedService, Func<CancellationToken, Task>>(service => service is IHostedLifecycleService lifecycleService
            ? [lifecycleService.StoppingAsync, lifecycleService.StopAsync, lifecycleService.StoppedAsync]
            : [service.StopAsync]));

    /// <summary>
    /// Disposes every service in turn after the disposal of their host failed. A disposal that fails or times out is
    /// ignored, because the first failure is the one that the test must show, and the next service is still disposed.
    /// </summary>
    /// <param name="services">The services to dispose.</param>
    /// <returns>A task that completes when every disposal has run.</returns>
    public Task DisposeAfterFailedDisposalAsync(IEnumerable<IHostedService> services) =>
        CleanUpAsync(services.Select<IHostedService, Func<CancellationToken, Task>>(service => _ => DisposeAsync(service)));

    private static async Task DisposeAsync(IHostedService service)
    {
        if (service is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            (service as IDisposable)?.Dispose();
        }
    }

    private async Task CleanUpAsync(IEnumerable<Func<CancellationToken, Task>> steps)
    {
        foreach (var step in steps)
        {
            // A step that blocks its thread returns no task to bound, so it gets a thread of its own.
            await RunStepAsync(token => Task.Run(() => step(token), token), "The clean-up").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Throws an <see cref="AggregateException"/> with <paramref name="message"/> when <paramref name="failures"/>
    /// holds any failure.
    /// </summary>
    /// <param name="failures">The failures collected by the steps.</param>
    /// <param name="message">What failed, for the exception message.</param>
    /// <exception cref="AggregateException"><paramref name="failures"/> is not empty.</exception>
    public static void ThrowIfFailed(List<Exception> failures, string message)
    {
        if (failures.Count > 0)
        {
            throw new AggregateException(
                $"{message} See the inner exceptions for the failing services and resources.",
                failures);
        }
    }

    private IEnumerable<Task<Exception?>> ResetSteps(IEnumerable<IResettableTestState> testStates) =>
        testStates.Select(testState => RunStepAsync(token => testState.ResetAsync(token).AsTask(), $"Resetting '{NameOf(testState)}'"));

    private static string NameOf(IResettableTestState testState) =>
        testState is SharedMock sharedMock ? $"{nameof(SharedMock)}<{sharedMock.ServiceType.Name}>" : testState.GetType().Name;

    private static string NameOf(IRestartableHostedService service) =>
        service is PausableHostedService pausable ? pausable.ServiceName : service.GetType().Name;

    /// <summary>
    /// Runs one step on a token of its own, bounded by <paramref name="timeLimit"/> or else by <see cref="StepTimeout"/>,
    /// and returns its failure, or <see langword="null"/> when it completed. Returns the failure instead of collecting it,
    /// so parallel steps share no list.
    /// </summary>
    private async Task<Exception?> RunStepAsync(Func<CancellationToken, Task> step, string description, TimeSpan? timeLimit = null)
    {
        var bound = timeLimit ?? StepTimeout;
        using var timeout = new CancellationTokenSource(bound, timeProvider);
        try
        {
            // WaitAsync bounds a step that ignores its token: the step keeps running in the background, but the
            // reset moves on so a stuck service or resource cannot block every later test.
            await step(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new TimeoutException($"{description} did not complete within {bound.TotalSeconds:0.###} seconds.");
        }
        catch (Exception exception)
        {
            return new InvalidOperationException($"{description} failed.", exception);
        }
    }
}
