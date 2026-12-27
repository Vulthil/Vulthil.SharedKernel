using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Vulthil.Messaging.RabbitMq.Topology;

namespace Vulthil.Messaging.RabbitMq.Management;

/// <summary>
/// The calls the topology check makes to the RabbitMQ management HTTP API, all in the virtual host of the AMQP
/// connection. Names go into the URL path escaped, so a queue or an exchange whose name holds a <c>/</c> or a
/// <c>%</c> addresses the right entity.
/// </summary>
internal sealed class RabbitMqManagementClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _httpClient;
    private readonly string _virtualHost;

    /// <remarks>
    /// The client lives as long as the application, so its own handler recycles pooled connections to follow a change
    /// in the broker's DNS address.
    /// </remarks>
    public RabbitMqManagementClient(RabbitMqManagementEndpoint endpoint, HttpMessageHandler? handler = null)
    {
#pragma warning disable CA2000 // The HttpClient owns the handler and disposes it in Dispose.
        _httpClient = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = PooledConnectionLifetime })
        {
            BaseAddress = endpoint.BaseUri,
            Timeout = RequestTimeout,
        };
#pragma warning restore CA2000
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{endpoint.UserName}:{endpoint.Password}")));
        _virtualHost = Uri.EscapeDataString(endpoint.VirtualHost);
    }

    /// <summary>
    /// Returns the tags of the queue's consumers, or <see langword="null"/> when the API shows no consumer details for
    /// the queue, as on a broker that does not collect statistics.
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetConsumerTagsAsync(string queue, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(RelativeUri($"api/queues/{_virtualHost}/{Escape(queue)}"), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("consumer_details", out var consumers) || consumers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return
        [
            .. consumers.EnumerateArray()
                .Select(static consumer => consumer.TryGetProperty("consumer_tag", out var tag) ? tag.GetString() : null)
                .OfType<string>(),
        ];
    }

    /// <summary>
    /// Returns what the API lists about the queue, or <see langword="null"/> when the queue does not exist.
    /// </summary>
    /// <remarks>
    /// The API updates its message counts some seconds late, and lists none for a queue that it has no statistics for
    /// yet; the counts of the <see cref="ManagementQueue"/> are then <see langword="null"/>.
    /// </remarks>
    public async Task<ManagementQueue?> GetQueueAsync(string queue, CancellationToken cancellationToken)
    {
        using var document = await GetQueueDocumentAsync(queue, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        return new ManagementQueue(
            GetCount(root, "messages"),
            GetCount(root, "messages_delayed"),
            root.TryGetProperty("arguments", out var arguments)
                && arguments.ValueKind == JsonValueKind.Object
                && arguments.TryGetProperty(RabbitMqQueueTopology.SingleActiveConsumerArgument, out var singleActiveConsumer)
                && singleActiveConsumer.ValueKind == JsonValueKind.True);
    }

    private static long? GetCount(JsonElement queue, string name)
        => queue.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt64() : null;

    /// <summary>
    /// Returns the arguments that the queue was declared with, or <see langword="null"/> when the queue does not exist.
    /// </summary>
    /// <remarks>
    /// A read through the API does not count as a use of the queue, so it does not renew an <c>x-expires</c> lease.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, JsonElement>?> GetQueueArgumentsAsync(string queue, CancellationToken cancellationToken)
    {
        using var document = await GetQueueDocumentAsync(queue, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        return document.RootElement.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object
            ? arguments.EnumerateObject().ToDictionary(static argument => argument.Name, static argument => argument.Value.Clone(), StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Returns every binding whose destination is the queue or the exchange of the same name, the two entities the bus
    /// binds for a queue.
    /// </summary>
    public async Task<IReadOnlyList<ManagementBinding>> GetBindingsIntoAsync(string queue, CancellationToken cancellationToken)
    {
        var queueBindings = await GetBindingsAsync($"api/queues/{_virtualHost}/{Escape(queue)}/bindings", cancellationToken).ConfigureAwait(false);
        var exchangeBindings = await GetBindingsAsync($"api/exchanges/{_virtualHost}/{Escape(queue)}/bindings/destination", cancellationToken).ConfigureAwait(false);

        // LavinMQ also lists the bindings to the queue of the same name under the exchange, so each list keeps only the
        // bindings to its own entity and no binding shows up twice.
        return
        [
            .. queueBindings.Where(static binding => binding.DestinationKind == RabbitMqBindingDestination.Queue),
            .. exchangeBindings.Where(static binding => binding.DestinationKind == RabbitMqBindingDestination.Exchange),
        ];
    }

    /// <remarks>
    /// <para>
    /// The properties key goes into the path escaped like a name, as the RabbitMQ management UI sends it. RabbitMQ lists
    /// the key already escaped and decodes the path segment twice; LavinMQ lists it as it is and decodes once.
    /// </para>
    /// <para>
    /// A <c>404</c> counts as removed: every process with the same topology checks the same queue, so another one can
    /// remove the binding first.
    /// </para>
    /// </remarks>
    public async Task DeleteBindingAsync(ManagementBinding binding, CancellationToken cancellationToken)
    {
        var destinationSegment = binding.DestinationKind == RabbitMqBindingDestination.Queue ? "q" : "e";
        var path = $"api/bindings/{_virtualHost}/e/{Escape(binding.Source)}/{destinationSegment}/{Escape(binding.Destination)}/{Escape(binding.PropertiesKey)}";

        using var response = await _httpClient.DeleteAsync(RelativeUri(path), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<IReadOnlyList<ManagementBinding>> GetBindingsAsync(string path, CancellationToken cancellationToken) =>
        await _httpClient.GetFromJsonAsync<List<ManagementBinding>>(RelativeUri(path), cancellationToken).ConfigureAwait(false) ?? [];

    private async Task<JsonDocument?> GetQueueDocumentAsync(string queue, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(RelativeUri($"api/queues/{_virtualHost}/{Escape(queue)}"), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string Escape(string name) => Uri.EscapeDataString(name);

    private static Uri RelativeUri(string path) => new(path, UriKind.Relative);
}
