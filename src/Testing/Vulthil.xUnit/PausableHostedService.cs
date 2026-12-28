using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vulthil.Extensions.Hosting;

namespace Vulthil.xUnit;

internal sealed partial class PausableHostedService(
    string serviceName,
    Func<IHostedService> createService,
    bool disposeService,
    IHostApplicationLifetime applicationLifetime,
    IOptions<HostOptions> hostOptions,
    ILogger<PausableHostedService> logger) : IRestartableHostedService, IAsyncDisposable
{
    private IHostedService? _service;
    private StrongBox<bool> _stopRequested = new();

    public string ServiceName => serviceName;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var previous = _service;
        _service = createService();

        // A registration that forwards to another singleton gives the same instance on every start, and that instance
        // must stay usable. So the previous instance is disposed only once a new one has replaced it.
        if (previous is not null && !ReferenceEquals(previous, _service))
        {
            await DisposeAsync(previous).ConfigureAwait(false);
        }

        _stopRequested = new StrongBox<bool>();
        await _service.StartAsync(cancellationToken).ConfigureAwait(false);

        if (_service is BackgroundService { ExecuteTask: { } executeTask })
        {
            _ = StopApplicationOnFaultAsync(executeTask, _stopRequested);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopRequested.Value = true;
        if (_service is not null)
        {
            await _service.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposeService && _service is { } service)
        {
            _service = null;
            await DisposeAsync(service).ConfigureAwait(false);
        }
    }

    private static async ValueTask DisposeAsync(IHostedService service)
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

    private async Task StopApplicationOnFaultAsync(Task executeTask, StrongBox<bool> stopRequested)
    {
        // The host watches the execute task of a BackgroundService, but only when the service is registered with it
        // directly. Without this watch, a worker that crashes would go unnoticed in the tests.
        try
        {
            await executeTask.ConfigureAwait(false);
        }
        catch (Exception exception) when (stopRequested.Value)
        {
            LogStopped(serviceName, exception);
        }
        catch (Exception exception)
        {
            LogFaulted(serviceName, exception);
            if (hostOptions.Value.BackgroundServiceExceptionBehavior == BackgroundServiceExceptionBehavior.StopHost)
            {
                applicationLifetime.StopApplication();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Service} ended with an exception after it was stopped")]
    private partial void LogStopped(string service, Exception exception);

    [LoggerMessage(Level = LogLevel.Critical, Message = "{Service} faulted")]
    private partial void LogFaulted(string service, Exception exception);
}
