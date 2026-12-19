using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Starts a <see cref="TopologyCheck"/> for each bus start when <see cref="RabbitMqTransportOptions.RemoveStaleBindings"/>
/// or <see cref="RabbitMqTransportOptions.RecreateChangedQueues"/> is on. Every check shares one management client, so
/// a pause and a resume of the bus reuse its HTTP connections.
/// </summary>
internal sealed class TopologyCheckFactory(
    IOptions<RabbitMqTransportOptions> options,
    IConnectionFactory connectionFactory,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory) : ITopologyCheckFactory, IDisposable
{
    private readonly ILogger<TopologyCheck> _logger = loggerFactory.CreateLogger<TopologyCheck>();
    private readonly Lock _gate = new();
    private RabbitMqManagementClient? _managementClient;
    private bool _endpointUnavailable;

    /// <remarks>
    /// Without the management API no check runs, so a changed queue would never be re-created; the declare then refuses
    /// it as it does when the option is off.
    /// </remarks>
    public bool RecreatesChangedQueues => options.Value.RecreateChangedQueues && TryGetManagementClient() is not null;

    public TopologyCheck? Start(IConnection connection, IReadOnlyList<ConsumedQueue> queues)
    {
        var settings = options.Value;
        if (!(settings.RemoveStaleBindings || settings.RecreateChangedQueues) || queues.Count == 0
            || TryGetManagementClient() is not { } managementClient)
        {
            return null;
        }

        var check = new TopologyCheck(
            queues,
            connection,
            managementClient,
            new TopologyCheckSettings(settings.TopologyCheckInterval, settings.RemoveStaleBindings, settings.RecreateChangedQueues),
            timeProvider,
            _logger);
        check.Start();
        return check;
    }

    /// <remarks>
    /// The answer only decides whether the bus logs an error, so a failed read never fails the start.
    /// </remarks>
    public async Task<bool?> HasSingleActiveConsumerAsync(string queue, CancellationToken cancellationToken)
    {
        if (TryGetManagementClient() is not { } managementClient)
        {
            return null;
        }

        try
        {
            return (await managementClient.GetQueueAsync(queue, cancellationToken).ConfigureAwait(false))?.SingleActiveConsumer;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose() => _managementClient?.Dispose();

    /// <remarks>
    /// A management address that cannot be derived turns the check off instead of failing the start, because the bus
    /// consumes correctly without it. The failure is logged once.
    /// </remarks>
    private RabbitMqManagementClient? TryGetManagementClient()
    {
        lock (_gate)
        {
            if (_managementClient is not null || _endpointUnavailable)
            {
                return _managementClient;
            }

            try
            {
                _managementClient = new RabbitMqManagementClient(RabbitMqManagementEndpoint.Create(options.Value.ManagementUri, connectionFactory));
            }
            catch (InvalidOperationException exception)
            {
                _endpointUnavailable = true;
                MessagingLog.ManagementEndpointUnavailable(_logger, exception);
            }

            return _managementClient;
        }
    }
}
