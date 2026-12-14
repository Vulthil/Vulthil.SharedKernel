using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

internal static class StaleBindings
{
    /// <summary>
    /// Returns <see langword="true"/> only when every consumer of the queue runs the same topology as this process. In a
    /// rolling deploy, the old and the new version consume the same queue for a while, and each one would see the
    /// other's bindings as stale: while any consumer has another fingerprint, or a tag without one, no process removes
    /// anything. The management API shows consumers some seconds late, so the list must also hold at least as many
    /// consumers as the broker counts live over AMQP, and one of this process's own tags: a list that misses a consumer
    /// that just started could hide one of another version. The list can hold more: RabbitMQ counts only the active
    /// consumer of a quorum queue with a single active consumer, and a consumer that just left stays listed for a while.
    /// </summary>
    public static bool ConsumersAgree(
        IReadOnlyCollection<string> consumerTags,
        uint liveConsumerCount,
        IReadOnlySet<string> ownConsumerTags,
        string fingerprint) =>
        consumerTags.Count >= liveConsumerCount
        && consumerTags.Any(ownConsumerTags.Contains)
        && consumerTags.All(tag => string.Equals(RabbitMqConsumerTag.GetFingerprint(tag), fingerprint, StringComparison.Ordinal));

    /// <summary>
    /// Returns the live bindings into the queue that the topology does not declare. The bus declares no binding with
    /// arguments, so a live binding with arguments is always stale. The default exchange's binding stays, and a binding
    /// to a destination kind that the API did not name cannot be addressed for removal, so it stays too.
    /// </summary>
    public static IReadOnlyList<ManagementBinding> Find(IEnumerable<ManagementBinding> liveBindings, IEnumerable<RabbitMqBinding> declaredBindings)
    {
        var declared = declaredBindings.ToHashSet();

        return liveBindings
            .Where(live => !live.IsFromDefaultExchange
                && live.ToRabbitMqBinding() is { } binding
                && (live.HasArguments || !declared.Contains(binding)))
            .ToList();
    }
}
