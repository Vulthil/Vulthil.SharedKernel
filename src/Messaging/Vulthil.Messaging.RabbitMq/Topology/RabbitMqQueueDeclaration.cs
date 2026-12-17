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
    private const ushort PreconditionFailed = 406;

    /// <remarks>
    /// With <paramref name="consumeChangedAsIs"/>, a queue or a queue exchange that exists with other settings is used as
    /// it is: the broker refuses its declare with <c>406 PRECONDITION_FAILED</c> and closes the channel, so the
    /// declaration records the difference on <see cref="RabbitMqQueueTopology.Drift"/> and goes on with a new channel.
    /// The topology check re-creates it later. Without it, the refusal is thrown.
    /// </remarks>
    public static async Task DeclareAsync(
        IConnection connection,
        RabbitMqQueueTopology topology,
        bool consumeChangedAsIs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await TryDeclareAsync(channel, topology.DeclareExchangeAsync, consumeChangedAsIs, cancellationToken).ConfigureAwait(false))
            {
                topology.Drift.MarkExchange();
                MessagingLog.ExchangeUsedAsIs(logger, topology.QueueName);
                channel = await ReplaceClosedChannelAsync(connection, channel, cancellationToken).ConfigureAwait(false);
            }

            await topology.DeclareDeadLetterAndRetryAsync(channel, cancellationToken).ConfigureAwait(false);

            if (!await TryDeclareAsync(channel, topology.DeclareQueueAsync, consumeChangedAsIs, cancellationToken).ConfigureAwait(false))
            {
                topology.Drift.MarkQueue();
                MessagingLog.QueueConsumedAsIs(logger, topology.QueueName);
                channel = await ReplaceClosedChannelAsync(connection, channel, cancellationToken).ConfigureAwait(false);
            }

            await topology.DeclareBindingsAsync(channel, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <paramref name="declare"/> and returns <see langword="false"/> when the broker refuses it because the entity
    /// exists with other settings and <paramref name="tolerateRefusal"/> is set.
    /// </summary>
    public static async Task<bool> TryDeclareAsync(
        IChannel channel,
        Func<IChannel, CancellationToken, Task> declare,
        bool tolerateRefusal,
        CancellationToken cancellationToken)
    {
        try
        {
            await declare(channel, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationInterruptedException exception) when (tolerateRefusal && IsPreconditionFailed(exception))
        {
            return false;
        }
    }

    public static bool IsPreconditionFailed(OperationInterruptedException exception) =>
        exception.ShutdownReason?.ReplyCode == PreconditionFailed;

    private static async Task<IChannel> ReplaceClosedChannelAsync(IConnection connection, IChannel closed, CancellationToken cancellationToken)
    {
        await closed.DisposeAsync().ConfigureAwait(false);
        return await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
