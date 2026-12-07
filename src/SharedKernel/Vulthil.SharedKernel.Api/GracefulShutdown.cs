using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Vulthil.SharedKernel.Api;

internal sealed partial class GracefulShutdown(
    IOptions<GracefulShutdownOptions> options,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<GracefulShutdown> logger) : IHostedLifecycleService, IHealthCheck
{
    private volatile bool _stopping;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(_stopping
            ? new HealthCheckResult(context.Registration.FailureStatus, "The application is stopping, so it takes no new traffic.")
            : HealthCheckResult.Healthy());

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        _stopping = true;

        var delay = options.Value.Delay.GetValueOrDefault();
        if (!StopComesFromThePlatform || delay <= TimeSpan.Zero)
        {
            return;
        }

        LogDelayingShutdown(logger, delay);

        // The host runs every StoppingAsync before it stops any hosted service, so the web server still answers while
        // this waits; the token fires when the host's shutdown timeout expires and ends the wait early.
        await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // A platform stops the application through its lifetime (a signal, a service stop, StopApplication), which fires
    // ApplicationStopping before the host stops. A direct StopAsync comes from code that owns the host, such as a test
    // host, and no router sends that host traffic.
    private bool StopComesFromThePlatform => lifetime.ApplicationStopping.IsCancellationRequested;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "The application is stopping: it reports not ready and keeps serving for {Delay} before its services stop.")]
    private static partial void LogDelayingShutdown(ILogger logger, TimeSpan delay);
}
