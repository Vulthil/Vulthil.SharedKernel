using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Starts a <see cref="StaleBindingSweeper"/> for each bus start when
/// <see cref="RabbitMqTransportOptions.RemoveStaleBindings"/> is on. Every sweeper shares one management client, so a
/// pause and a resume of the bus reuse its HTTP connections.
/// </summary>
internal sealed class StaleBindingSweeperFactory(
    IOptions<RabbitMqTransportOptions> options,
    IConnectionFactory connectionFactory,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory) : IStaleBindingSweeperFactory, IDisposable
{
    private readonly ILogger<StaleBindingSweeper> _logger = loggerFactory.CreateLogger<StaleBindingSweeper>();
    private RabbitMqManagementClient? _managementClient;

    /// <remarks>
    /// A management address that cannot be derived turns the removal off for this start instead of failing it, because
    /// the bus consumes correctly without the removal.
    /// </remarks>
    public StaleBindingSweeper? Start(IConnection connection, IReadOnlyList<ConsumedQueue> queues)
    {
        var settings = options.Value;
        if (!settings.RemoveStaleBindings || queues.Count == 0)
        {
            return null;
        }

        try
        {
            _managementClient ??= new RabbitMqManagementClient(RabbitMqManagementEndpoint.Create(settings.ManagementUri, connectionFactory));
        }
        catch (InvalidOperationException exception)
        {
            MessagingLog.ManagementEndpointUnavailable(_logger, exception);
            return null;
        }

        var sweeper = new StaleBindingSweeper(queues, connection, _managementClient, settings.StaleBindingCheckInterval, timeProvider, _logger);
        sweeper.Start();
        return sweeper;
    }

    public void Dispose() => _managementClient?.Dispose();
}
