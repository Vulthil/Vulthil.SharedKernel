using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq.Management;

/// <summary>
/// Where and as whom the bus calls the RabbitMQ management HTTP API. It is a class rather than a record, so a
/// generated <c>ToString</c> never writes the password into a log.
/// </summary>
internal sealed class RabbitMqManagementEndpoint
{
    private const int HttpPort = 15672;
    private const int HttpsPort = 15671;
    private const char PathSeparator = '/';

    private RabbitMqManagementEndpoint(Uri baseUri, string userName, string password, string virtualHost)
    {
        BaseUri = baseUri;
        UserName = userName;
        Password = password;
        VirtualHost = virtualHost;
    }

    public Uri BaseUri { get; }

    public string UserName { get; }

    public string Password { get; }

    public string VirtualHost { get; }

    /// <summary>
    /// Uses <paramref name="managementUri"/> when it is set, and otherwise the AMQP host on the management plugin's
    /// default port (the TLS port when AMQP uses TLS). The login comes from the user info of
    /// <paramref name="managementUri"/> when it has one, and otherwise from the AMQP connection, so a broker user with
    /// the <c>management</c> tag needs no second login. The virtual host is always the AMQP one, because the bindings to
    /// check are the ones the bus declares there.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="managementUri"/> is not set and the connection factory is not a <see cref="ConnectionFactory"/>,
    /// so the AMQP host is unknown.
    /// </exception>
    public static RabbitMqManagementEndpoint Create(Uri? managementUri, IConnectionFactory connectionFactory)
    {
        var uri = managementUri ?? DefaultUri(connectionFactory);
        var (userName, password) = ParseUserInfo(uri) ?? (connectionFactory.UserName, connectionFactory.Password);
        var baseUri = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri;

        return new RabbitMqManagementEndpoint(WithTrailingSlash(baseUri), userName, password, connectionFactory.VirtualHost);
    }

    private static Uri DefaultUri(IConnectionFactory connectionFactory)
    {
        if (connectionFactory is not ConnectionFactory { HostName: { Length: > 0 } hostName } factory)
        {
            throw new InvalidOperationException(
                $"The RabbitMQ management API address cannot be derived from the AMQP connection. Set " +
                $"{nameof(RabbitMqTransportOptions)}.{nameof(RabbitMqTransportOptions.ManagementUri)}.");
        }

        var tls = factory.Ssl.Enabled;
        return new UriBuilder(tls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, hostName, tls ? HttpsPort : HttpPort).Uri;
    }

    private static (string UserName, string Password)? ParseUserInfo(Uri uri)
    {
        if (uri.UserInfo.Length == 0)
        {
            return null;
        }

        var separator = uri.UserInfo.IndexOf(':', StringComparison.Ordinal);
        return separator < 0
            ? (Uri.UnescapeDataString(uri.UserInfo), string.Empty)
            : (Uri.UnescapeDataString(uri.UserInfo[..separator]), Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]));
    }

    /// <remarks>
    /// A relative request path replaces the last segment of a base address that does not end in a slash, so a
    /// management API behind a path prefix (such as <c>https://host/rabbitmq</c>) needs the slash.
    /// </remarks>
    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsolutePath[^1] == PathSeparator ? uri : new UriBuilder(uri) { Path = $"{uri.AbsolutePath}{PathSeparator}" }.Uri;
}
