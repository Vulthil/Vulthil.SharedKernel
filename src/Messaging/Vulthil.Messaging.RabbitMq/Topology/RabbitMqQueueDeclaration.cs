using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.RabbitMq.Logging;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Declares the topology of one queue (see <see cref="RabbitMqQueueTopology"/>) on channels of its own, so a declare
/// that the broker refuses closes none of the channels that consume or publish.
/// </summary>
internal static class RabbitMqQueueDeclaration
{
    /// <remarks>
    /// With <paramref name="consumeChangedAsIs"/>, a queue or a queue exchange that exists with other settings is used as
    /// it is: the broker refuses its declare with <c>406 PRECONDITION_FAILED</c> and closes the channel, so the
    /// declaration records the difference on <see cref="RabbitMqQueueTopology.Drift"/> and goes on with a new channel.
    /// The topology check re-creates it later. Otherwise every refusal is logged as an error that says how to fix it,
    /// and thrown.
    /// </remarks>
    public static async Task DeclareAsync(
        IConnection connection,
        RabbitMqQueueTopology topology,
        bool consumeChangedAsIs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var queue = topology.QueueName;
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await DeclareChangeableAsync(
                channel,
                topology.DeclareExchangeAsync,
                consumeChangedAsIs,
                reason => MessagingLog.QueueExchangeSettingsRefused(logger, queue, reason),
                cancellationToken).ConfigureAwait(false))
            {
                topology.Drift.MarkExchange();
                MessagingLog.ExchangeUsedAsIs(logger, queue);
                channel = await ReplaceClosedChannelAsync(connection, channel, cancellationToken).ConfigureAwait(false);
            }

            await RabbitMqDeclareRefusal.DeclareOrExplainAsync(
                () => topology.DeclareDeadLetterAndRetryAsync(channel, cancellationToken),
                reason => MessagingLog.DeadLetterOrRetrySettingsRefused(logger, queue, reason)).ConfigureAwait(false);

            if (!await DeclareChangeableAsync(
                channel,
                topology.DeclareQueueAsync,
                consumeChangedAsIs,
                reason => MessagingLog.QueueSettingsRefused(logger, queue, reason),
                cancellationToken).ConfigureAwait(false))
            {
                topology.Drift.MarkQueue();
                MessagingLog.QueueConsumedAsIs(logger, queue);
                channel = await ReplaceClosedChannelAsync(connection, channel, cancellationToken).ConfigureAwait(false);
            }

            await RabbitMqDeclareRefusal.DeclareOrExplainAsync(
                () => topology.DeclareBindingsAsync(channel, cancellationToken),
                reason => MessagingLog.SubscribedExchangeSettingsRefused(logger, queue, reason)).ConfigureAwait(false);
        }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <paramref name="declare"/> and returns <see langword="false"/> when the broker refuses it because the entity
    /// exists with other settings.
    /// </summary>
    public static async Task<bool> TryDeclareAsync(IChannel channel, Func<IChannel, CancellationToken, Task> declare, CancellationToken cancellationToken)
    {
        try
        {
            await declare(channel, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationInterruptedException exception) when (RabbitMqDeclareRefusal.IsRefusal(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// Declares an entity that the topology check can re-create: a refusal returns <see langword="false"/> when
    /// <paramref name="consumeChangedAsIs"/> is set, and is explained and thrown otherwise.
    /// </summary>
    private static async Task<bool> DeclareChangeableAsync(
        IChannel channel,
        Func<IChannel, CancellationToken, Task> declare,
        bool consumeChangedAsIs,
        Action<string> explain,
        CancellationToken cancellationToken)
    {
        if (consumeChangedAsIs)
        {
            return await TryDeclareAsync(channel, declare, cancellationToken).ConfigureAwait(false);
        }

        await RabbitMqDeclareRefusal.DeclareOrExplainAsync(() => declare(channel, cancellationToken), explain).ConfigureAwait(false);
        return true;
    }

    private static async Task<IChannel> ReplaceClosedChannelAsync(IConnection connection, IChannel closed, CancellationToken cancellationToken)
    {
        await closed.DisposeAsync().ConfigureAwait(false);
        return await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
