using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Varig;
using Varig.Messaging;
using Vulthil.Messaging.Transport;

namespace Vulthil.Varig.Messaging;

/// <summary>Registers the Vulthil.Messaging bus as Varig's message transport.</summary>
public static class MessagingVarigBuilderExtensions
{
    /// <summary>
    /// Sends the messages of Varig's outbox through the application's Vulthil.Messaging transport: it publishes each
    /// message, or sends it to the endpoint that <see cref="VulthilMessagingBuilder.SendTo{TMessage}"/> sets.
    /// </summary>
    /// <param name="varig">The Varig builder.</param>
    /// <param name="configure">Sets the endpoints of the messages to send instead of publish.</param>
    /// <returns>The Varig builder, to chain registrations.</returns>
    /// <remarks>
    /// <para>
    /// The application registers the transport itself, with <c>AddMessaging</c>. A message keeps Varig's message id
    /// (<c>{WorkflowId}:{Name}</c>), so an inbox drops the copy that Varig sends again after a crash, and carries the
    /// workflow id in the <c>varig-workflow-id</c> header. The publish filters of Vulthil.Messaging do not run for it,
    /// so its transactional outbox never stores a message that Varig's outbox already stores.
    /// </para>
    /// <para>
    /// It replaces any other message transport, such as Varig.RabbitMq's. A second call adds the endpoints it sets.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="varig"/> is <see langword="null"/>.</exception>
    public static VarigBuilder UseVulthilMessaging(this VarigBuilder varig, Action<VulthilMessagingBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(varig);
        var options = FindOptions(varig.Services) ?? AddServices(varig.Services);
        configure?.Invoke(new VulthilMessagingBuilder(options));
        return varig;
    }

    private static MessagingTransportOptions? FindOptions(IServiceCollection services) =>
        services
            .Where(descriptor => descriptor.ServiceType == typeof(MessagingTransportOptions))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<MessagingTransportOptions>()
            .FirstOrDefault();

    private static MessagingTransportOptions AddServices(IServiceCollection services)
    {
        var options = new MessagingTransportOptions();
        services.AddSingleton(options);
        services.Replace(ServiceDescriptor.Singleton<IMessageTransport>(provider => new VulthilMessagingTransport(
            provider.GetRequiredService<ITransportPublisher>(),
            provider.GetRequiredService<ITransportSendEndpointProvider>(),
            options)));
        return options;
    }
}
