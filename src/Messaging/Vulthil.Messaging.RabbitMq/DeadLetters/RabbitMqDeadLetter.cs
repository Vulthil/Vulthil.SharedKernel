using System.Collections;
using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq.DeadLetters;

/// <summary>
/// A message in a dead-letter queue, with where it died the last time. The broker writes that into the message's
/// <c>x-death</c> header, the newest death first. The exchange and the routing key in it are those the message had when it
/// reached the queue, so they are right also after the message moved, which changes the message's own exchange and can
/// change its routing key.
/// </summary>
/// <param name="Message">The message as the broker returned it.</param>
/// <param name="QueueName">The queue the message died in, or <see langword="null"/> when the message has no readable <c>x-death</c> header.</param>
/// <param name="Exchange">The exchange the message came through before it died, or <see langword="null"/> when it is not known.</param>
/// <param name="RoutingKey">The routing key the message had before it died.</param>
/// <param name="ReturnCount">How often the message was returned to its queue, as far as the broker counts it.</param>
internal sealed record RabbitMqDeadLetter(BasicGetResult Message, string? QueueName, string? Exchange, string RoutingKey, int ReturnCount)
{
    private const string DeathQueue = "queue";
    private const string DeathExchange = "exchange";
    private const string DeathRoutingKeys = "routing-keys";

    public static RabbitMqDeadLetter Read(BasicGetResult message)
    {
        var headers = message.BasicProperties.Headers;
        var returnCount = RabbitMqConstants.GetCount(headers, RabbitMqConstants.DeliveryCountHeader);
        if (headers is null
            || !headers.TryGetValue(RabbitMqConstants.DeathHeader, out var value)
            || value is not IList { Count: > 0 } deaths
            || deaths[0] is not IDictionary<string, object?> death)
        {
            return new RabbitMqDeadLetter(message, QueueName: null, Exchange: null, message.RoutingKey, returnCount);
        }

        return new RabbitMqDeadLetter(
            message,
            RabbitMqConstants.GetHeaderString(death, DeathQueue),
            RabbitMqConstants.GetHeaderString(death, DeathExchange),
            ReadRoutingKey(death) ?? message.RoutingKey,
            returnCount);
    }

    /// <remarks>
    /// The list also names the extra routing keys of a <c>CC</c> header; the message's own key is the first one.
    /// </remarks>
    private static string? ReadRoutingKey(IDictionary<string, object?> death) =>
        death.TryGetValue(DeathRoutingKeys, out var value) && value is IList { Count: > 0 } routingKeys
            ? RabbitMqConstants.AsText(routingKeys[0])
            : null;
}
