using RabbitMQ.Client;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.RabbitMq.Publishing;

/// <summary>
/// Checks that the broker of a connection can hold a message until its delivery time. A broker that cannot ignores the
/// <see cref="MessageHeaders.DeliveryTime"/> header and delivers the message at once, so the transport must not publish
/// the message to it.
/// </summary>
internal static class DelayedDeliverySupport
{
    private const string SupportedProduct = "RabbitMQ";

    private static readonly Version FirstSupportedVersion = new(4, 4);

    /// <summary>
    /// Throws when the message has a delivery time and the broker cannot hold it until then.
    /// </summary>
    /// <remarks>
    /// The properties are read at each publish, because the client can recover the connection to another node or to a
    /// broker with another version. They name the version of the connected node only, so a cluster that still has an older
    /// node passes the check.
    /// </remarks>
    /// <param name="connection">The connection that the message is published on.</param>
    /// <param name="message">The message to publish.</param>
    /// <exception cref="NotSupportedException">The broker cannot hold the message.</exception>
    public static void ThrowIfUnsupported(IConnection connection, RabbitMqOutgoingMessage message)
    {
        if (message.Properties.Headers?.ContainsKey(MessageHeaders.DeliveryTime) is not true)
        {
            return;
        }

        var product = GetServerProperty(connection, "product");
        var version = GetServerProperty(connection, "version");
        if (!string.Equals(product, SupportedProduct, StringComparison.OrdinalIgnoreCase) || ParseVersion(version) < FirstSupportedVersion)
        {
            throw new NotSupportedException(
                $"The message has a delivery time, but the broker '{product ?? "unknown"} {version ?? "(unknown version)"}' cannot hold a message until then and would deliver it at once, so the message is not published. "
                + $"A delivery time needs {SupportedProduct} {FirstSupportedVersion} or later.");
        }
    }

    /// <remarks>
    /// A pre-release version, such as <c>4.4.0-rc.1</c>, counts as its release. A version that cannot be read counts as
    /// one that is too old.
    /// </remarks>
    private static Version ParseVersion(string? version)
    {
        var suffix = version.AsSpan().IndexOfAny('-', '+');
        var release = suffix < 0 ? version : version![..suffix];
        return Version.TryParse(release, out var parsed) ? parsed : new Version(0, 0);
    }

    private static string? GetServerProperty(IConnection connection, string name)
        => connection.ServerProperties is { } properties ? RabbitMqConstants.GetHeaderString(properties, name) : null;
}
