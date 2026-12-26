using System.Security.Cryptography;
using System.Text;
using Vulthil.Messaging.Abstractions.Consumers;

namespace Vulthil.Messaging.Inbox;

/// <summary>
/// Builds the key that a marker is recorded under. A delivery's idempotency key is only unique within one consumer and
/// one message type: every consumer of a message sees the same message id, and two message types can share a business
/// key such as an order id. The marker key therefore starts with a hash of the consumer type, the message type the
/// consumer is registered for, and the type of the delivered message.
/// </summary>
/// <remarks>
/// Markers outlive a deployment, so the format is a storage contract: a change makes the recorded markers unreadable.
/// </remarks>
internal static class InboxMarkerKey
{
    private const int MaxLength = 256;
    private const int ScopeHashBytes = 16;

    public static string For<TMessage>(IMessageContext<TMessage> context, string idempotencyKey)
        where TMessage : notnull
    {
        // Type.FullName holds the assembly version of each generic type argument, so the markers of a generic consumer
        // would stop matching on every new version. Type.ToString() holds no assembly names.
        var scope = $"{context.ConsumerType}|{typeof(TMessage)}|{context.Message.GetType()}";
        var markerKey = $"{Hash(scope)[..(ScopeHashBytes * 2)]}:{idempotencyKey}";

        return markerKey.Length <= MaxLength ? markerKey : Hash(markerKey);
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
