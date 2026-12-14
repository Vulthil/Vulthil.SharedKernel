namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// A consumer tag of the bus carries the fingerprint of the bindings that its process declares for the queue (see
/// <see cref="RabbitMqQueueTopology.Fingerprint"/>). The RabbitMQ management API lists the tags of a queue's
/// consumers, so it shows which of them run the same topology: <see cref="StaleBindings.ConsumersAgree"/> removes
/// bindings only when all of them do.
/// </summary>
internal static class RabbitMqConsumerTag
{
    private const string Prefix = "vulthil";
    private const char Separator = '.';

    public static string Create(string fingerprint) => $"{Prefix}{Separator}{fingerprint}{Separator}{Guid.NewGuid():N}";

    /// <summary>
    /// Returns <see langword="null"/> for a tag that <see cref="Create"/> did not make, such as a tag that the broker
    /// generated for another client or for a version of this library without fingerprints.
    /// </summary>
    public static string? GetFingerprint(string consumerTag) =>
        consumerTag.Split(Separator) is [Prefix, { Length: > 0 } fingerprint, { Length: > 0 }]
            ? fingerprint
            : null;
}
