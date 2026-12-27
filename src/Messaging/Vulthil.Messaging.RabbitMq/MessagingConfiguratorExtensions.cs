using Aspire.RabbitMQ.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.RabbitMq.DeadLetters;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.RabbitMq.Publishing;
using Vulthil.Messaging.RabbitMq.Requests;
using Vulthil.Messaging.RabbitMq.Sending;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.RabbitMq;

/// <summary>
/// Extension methods for configuring the RabbitMQ transport on an <see cref="IMessagingConfigurator"/>.
/// </summary>
public static class MessagingConfiguratorExtensions
{
    /// <summary>
    /// Configures the messaging infrastructure to use RabbitMQ as the transport. At host start the configured
    /// queue definitions are validated against the RabbitMQ topology contract — a queue's own exchange must be
    /// <see cref="MessagingExchangeType.Fanout"/> — so a misconfiguration fails fast instead of silently
    /// dropping deliveries (see <see cref="RabbitMqQueueTopologyValidator"/>).
    /// </summary>
    /// <param name="configurator">The messaging configurator.</param>
    /// <param name="connectionStringKey">The Aspire connection-string key for the RabbitMQ resource.</param>
    /// <param name="configureSettings">
    /// Optional callback for tuning the Aspire client settings.
    /// Setting <see cref="RabbitMQClientSettings.DisableTracing"/> to <see langword="true"/> also suppresses the Vulthil transport's
    /// activity source, so the entire RabbitMQ tracing pipeline (Aspire client + Vulthil transport) can be toggled with a single flag.
    /// </param>
    /// <param name="configureConnectionFactory">Optional callback for tuning the underlying <see cref="ConnectionFactory"/>.</param>
    /// <param name="configureTransport">
    /// Optional callback for tuning the Vulthil RabbitMQ transport (e.g. the publish channel pool size). Options are
    /// first bound from the <c>Messaging:RabbitMq</c> configuration section; this callback then runs and takes precedence.
    /// </param>
    /// <returns>The same configurator, for chaining.</returns>
    public static IMessagingConfigurator UseRabbitMq(
        this IMessagingConfigurator configurator,
        string connectionStringKey = "rabbitMq",
        Action<RabbitMQClientSettings>? configureSettings = null,
        Action<ConnectionFactory>? configureConnectionFactory = null,
        Action<RabbitMqTransportOptions>? configureTransport = null)
    {
        var tracingEnabled = true;
        var healthChecksEnabled = true;

        configurator.HostApplicationBuilder.AddRabbitMQClient(
            connectionStringKey,
            settings =>
            {
                configureSettings?.Invoke(settings);
                tracingEnabled = !settings.DisableTracing;
                healthChecksEnabled = !settings.DisableHealthChecks;
            },
            configureConnectionFactory);

        var services = configurator.HostApplicationBuilder.Services;

        var transportOptionsBuilder = services.AddOptions<RabbitMqTransportOptions>()
            .Bind(configurator.HostApplicationBuilder.Configuration.GetSection(RabbitMqTransportOptions.SectionName));
        if (configureTransport is not null)
        {
            transportOptionsBuilder.Configure(configureTransport);
        }
        transportOptionsBuilder
            .Validate(
                static options => options.TopologyCheckInterval > TimeSpan.Zero
                    && options.TopologyCheckInterval <= RabbitMqTransportOptions.MaxTopologyCheckInterval,
                $"{nameof(RabbitMqTransportOptions.TopologyCheckInterval)} must be more than zero and at most 49 days.")
            .Validate(
                static options => options.ManagementUri is null || IsHttpUri(options.ManagementUri),
                $"{nameof(RabbitMqTransportOptions.ManagementUri)} must be an absolute http or https address.")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RabbitMqTransportOptions>, RabbitMqQueueTopologyValidator>());

        services.AddSingleton<RabbitMqBusStartupStatus>();
        services.AddSingleton<RabbitMqConsumerChannelStatus>();
        services.AddSingleton<ITopologyCheckFactory, TopologyCheckFactory>();
        services.AddSingleton<RabbitMqBus>();
        services.AddSingleton<ITransport>(sp => sp.GetRequiredService<RabbitMqBus>());

        services.AddSingleton<RabbitMqChannelPool>();

        services.AddSingleton<RabbitMqPublisher>();
        services.AddSingleton<ITransportPublisher>(sp => sp.GetRequiredService<RabbitMqPublisher>());
        services.AddSingleton<IInternalPublisher>(sp => sp.GetRequiredService<RabbitMqPublisher>());

        services.AddSingleton<ITransportSendEndpointProvider, RabbitMqSendEndpointProvider>();

        // Public IPublisher / ISendEndpointProvider are the scoped filtering facades over the transport terminals.
        services.AddPublishFiltering();

        // ResponseListener is lazily initialized on the first IRequester.RequestAsync call.
        // Services that never make request/reply calls do not pay the cost of declaring a reply queue.
        services.AddSingleton<ResponseListener>();
        services.AddSingleton<IRequester, RabbitMqRequester>();

        services.AddSingleton<IDeadLetterReplayer, RabbitMqDeadLetterReplayer>();

        if (tracingEnabled)
        {
            services
                .AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddVulthilRabbitMqInstrumentation());
        }

        if (healthChecksEnabled)
        {
            services
                .AddHealthChecks()
                .AddCheck<RabbitMqBusHealthCheck>(
                    name: "vulthil_messaging_rabbitmq_bus",
                    failureStatus: HealthStatus.Unhealthy,
                    tags: ["ready", "messaging", "rabbitmq"]);
        }

        return configurator;
    }

    private static bool IsHttpUri(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
