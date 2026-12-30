using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Management;

namespace Vulthil.Messaging.RabbitMq.Topology;

/// <summary>
/// Re-creates a queue, or a queue's own exchange, that exists with other settings than the bus declares. The broker
/// cannot change the settings of a queue or an exchange, so the bus deletes it and declares it again. A holding queue
/// takes the messages that are published while it is gone, and the bus moves them into the queue afterwards.
/// </summary>
/// <remarks>
/// <para>
/// The topology check re-creates only when every consumer of the queue runs this process's topology, so no consumer
/// declares the old settings again. An exclusive lock queue lets only one process re-create the queue at a time, and
/// the broker deletes it when that process's connection closes.
/// </para>
/// <para>
/// A queue that differs is drained before the delete: new messages go to the holding queue, and the run waits up to
/// <see cref="DrainTimeout"/> until the consumers have handled the messages in the queue. So a busy queue is re-created
/// too, not only one that a check happens to find idle. A drain that does not end in time leaves a back-off on the broker
/// (see <see cref="DrainBackoff"/>), so no process drains the queue again until it ends; until then a process re-creates
/// the queue only at a check that finds it idle.
/// </para>
/// <para>
/// Every step can run again: a holding queue that a stopped run leaves is found by the next check, which moves its
/// messages into the queue and deletes it (see <see cref="TryFinishAsync"/>).
/// </para>
/// <para>
/// A message that waits for its delivery time cannot be taken out of a queue, so a delete would lose it. A queue that
/// holds such a message is not re-created until the broker delivered it, and a holding queue that took one stays until
/// then: each check moves the messages that are due.
/// </para>
/// </remarks>
internal sealed class QueueRecreator(IConnection connection, RabbitMqManagementClient managementClient, TimeProvider timeProvider, ILogger logger)
{
    private const ushort ResourceLocked = 405;

    private static readonly TimeSpan EmptyQueueWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EmptyQueuePollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StatisticsLag = TimeSpan.FromSeconds(6);

    // New messages wait in the holding queue for the whole drain, so the drain is short, and a queue that does not
    // become idle in that time is drained again only after a back-off.
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMinutes(1);

    // While the held messages move before the route swap, the queue gets new messages only as fast as the bus moves
    // them, so that move stops after this budget and the rest moves after the swap.
    private static readonly TimeSpan MoveBeforeRouteSwapBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Re-creates what differs, or finishes a run that a holding queue shows is under way.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the queue and its exchange have the declared settings; <see langword="false"/> when
    /// another process holds the lock or the queue is not idle yet, so a later check tries again.
    /// </returns>
    public Task<bool> TryRecreateAsync(RabbitMqQueueTopology topology, bool holdingQueueExists, CancellationToken cancellationToken) =>
        RunUnderLockAsync(topology, recreateChanged: true, holdingQueueExists, cancellationToken);

    /// <summary>
    /// Finishes a run that a stopped process left: restores the routes into the queue, moves the messages of the
    /// holding queue into the queue, and deletes the holding queue. It re-creates nothing, so it needs no agreement of
    /// the queue's consumers, only the lock, which shows that no run is under way.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the routes are back and the messages that are due moved; <see langword="false"/> when
    /// another process holds the lock.
    /// </returns>
    public Task<bool> TryFinishAsync(RabbitMqQueueTopology topology, CancellationToken cancellationToken) =>
        RunUnderLockAsync(topology, recreateChanged: false, holdingQueueExists: true, cancellationToken);

    private async Task<bool> RunUnderLockAsync(RabbitMqQueueTopology topology, bool recreateChanged, bool holdingQueueExists, CancellationToken cancellationToken)
    {
        if (!await TryTakeLockAsync(topology, cancellationToken).ConfigureAwait(false))
        {
            MessagingLog.QueueRecreateLockHeld(logger, topology.QueueName);
            return false;
        }

        try
        {
            return await RecreateAsync(topology, recreateChanged, holdingQueueExists, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLockAsync(topology).ConfigureAwait(false);
        }
    }

    /// <remarks>
    /// <para>
    /// The queue is deleted only while it holds no message and the management API lists none, in work or waiting for its
    /// delivery time, and its own exchange only while the retry queue holds no message, because the retry queue dead-letters into that exchange and
    /// the broker drops a message that it dead-letters to an exchange that does not exist.
    /// </para>
    /// <para>
    /// Each route into the holding queue is added before the route it stands in for goes away, and removed only after
    /// that route exists again, so a message published in between reaches the holding queue, the queue, or both; it is
    /// never lost, but it can arrive twice. When the run cut the queue's route, most held messages move into the queue
    /// before the route is back, so they stay ahead of the new ones (see
    /// <see cref="MoveHeldMessagesBeforeTheRouteSwapAsync"/>); the holding queue is emptied into the queue only after the
    /// last route into it is gone, so no message arrives in it after the move. A run that only finishes adds no route into
    /// the holding queue, because the queue would get every message published in that time twice.
    /// </para>
    /// <para>
    /// The queue and its exchange are declared first in both modes, so a finish creates either one when it is missing.
    /// Without <paramref name="recreateChanged"/> a refused declare re-creates nothing, and the queue's recorded drift
    /// stays for a later re-create.
    /// </para>
    /// <para>
    /// The drain back-off is read and written only under the lock, so two processes never drain the queue on the same
    /// stale back-off.
    /// </para>
    /// </remarks>
    private async Task<bool> RecreateAsync(RabbitMqQueueTopology topology, bool recreateChanged, bool holdingQueueExists, CancellationToken cancellationToken)
    {
        var exchangeDeclared = await DeclaresAsync(topology.DeclareExchangeAsync, cancellationToken).ConfigureAwait(false);
        var queueDeclared = await DeclaresAsync(topology.DeclareQueueAsync, cancellationToken).ConfigureAwait(false);
        var exchangeDiffers = recreateChanged && !exchangeDeclared;
        var queueDiffers = recreateChanged && !queueDeclared;
        if (!exchangeDiffers && !queueDiffers && !holdingQueueExists)
        {
            topology.Drift.Clear();
            return true;
        }

        // No drain empties a queue that holds a message for later, so the queue keeps its route and its settings for now.
        var queueHoldsDelayedMessages = queueDiffers
            && await managementClient.GetQueueAsync(topology.QueueName, cancellationToken).ConfigureAwait(false) is { MessagesDelayed: > 0 };
        var recreateQueue = queueDiffers && !queueHoldsDelayedMessages;
        var recreate = exchangeDiffers || recreateQueue;
        if (!recreate && !holdingQueueExists)
        {
            MessagingLog.QueueRecreateWaiting(logger, topology.QueueName);
            return false;
        }

        var backoffArguments = recreateQueue
            ? await managementClient.GetQueueArgumentsAsync(topology.DrainBackoffQueueName, cancellationToken).ConfigureAwait(false)
            : null;
        var backoff = backoffArguments is null ? null : DrainBackoff.FromArguments(backoffArguments);
        var drain = recreateQueue && (backoff is null || timeProvider.GetUtcNow() >= backoff.RetryAt);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);
        if (!await CanRecreateAsync(channel, topology, exchangeDiffers, queueMustBeIdle: recreateQueue && !drain, cancellationToken).ConfigureAwait(false))
        {
            MessagingLog.QueueRecreateWaiting(logger, topology.QueueName);
            return false;
        }

        if (recreate)
        {
            await RouteToHoldingQueueAsync(channel, topology, exchangeDiffers, cancellationToken).ConfigureAwait(false);
        }

        var queueRecreated = !queueDiffers
            || recreateQueue && await TryRecreateQueueAsync(channel, topology, drain, cancellationToken).ConfigureAwait(false);

        await topology.DeclareDeadLetterAndRetryAsync(channel, cancellationToken).ConfigureAwait(false);
        // Only a re-create cuts the queue's own route. While the queue keeps it, every new message reaches the queue, so a
        // move before the route swap would not keep the order.
        var moved = recreate
            ? await MoveHeldMessagesBeforeTheRouteSwapAsync(channel, topology, cancellationToken).ConfigureAwait(false)
            : 0;
        await topology.DeclareBindingsAsync(channel, cancellationToken).ConfigureAwait(false);
        await topology.UnbindSubscriptionsFromQueueAsync(channel, topology.HoldingQueueName, cancellationToken).ConfigureAwait(false);
        await channel.QueueUnbindAsync(topology.HoldingQueueName, topology.QueueName, string.Empty, arguments: null, cancellationToken: cancellationToken).ConfigureAwait(false);

        moved += await MoveHeldMessagesAsync(topology, uint.MaxValue, deadline: null, cancellationToken).ConfigureAwait(false);
        if (moved > 0)
        {
            MessagingLog.HeldMessagesMoved(logger, topology.QueueName, moved);
        }

        if (!queueRecreated && drain)
        {
            await RecordFailedDrainAsync(channel, topology, backoff, backoffQueueExists: backoffArguments is not null, cancellationToken).ConfigureAwait(false);
        }
        else if (queueRecreated && backoffArguments is not null)
        {
            await channel.QueueDeleteAsync(topology.DrainBackoffQueueName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await DeleteEmptyHoldingQueueAsync(channel, topology, cancellationToken).ConfigureAwait(false);
        if (!queueRecreated)
        {
            MessagingLog.QueueRecreateWaiting(logger, topology.QueueName);
            return false;
        }

        if (recreateChanged)
        {
            topology.Drift.Clear();
        }

        return true;
    }

    /// <summary>
    /// Declares the holding queue, re-creates the queue's own exchange when it differs, and routes every message that
    /// reaches the exchange also into the holding queue.
    /// </summary>
    private async Task RouteToHoldingQueueAsync(IChannel channel, RabbitMqQueueTopology topology, bool exchangeDiffers, CancellationToken cancellationToken)
    {
        var holdingQueue = topology.HoldingQueueName;
        await channel.QueueDeclareAsync(holdingQueue, durable: true, exclusive: false, autoDelete: false, QuorumArguments(), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (exchangeDiffers)
        {
            await RecreateExchangeAsync(channel, topology, cancellationToken).ConfigureAwait(false);
        }

        await channel.QueueBindAsync(holdingQueue, topology.QueueName, string.Empty, cancellationToken: cancellationToken).ConfigureAwait(false);
        await topology.DeclareSubscriptionBindingsAsync(channel, cancellationToken).ConfigureAwait(false);
        await topology.UnbindSubscriptionsFromQueueAsync(channel, holdingQueue, cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// A message that waits for its delivery time is not a ready message, so the move did not take it, and AMQP does not
    /// count it. Only the management API does, some seconds late (see <see cref="StatisticsLag"/>), so the queue is
    /// deleted only when the API still lists no message after that time.
    /// </remarks>
    private async Task DeleteEmptyHoldingQueueAsync(IChannel channel, RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        await Task.Delay(StatisticsLag, timeProvider, cancellationToken).ConfigureAwait(false);
        var listed = await managementClient.GetQueueAsync(topology.HoldingQueueName, cancellationToken).ConfigureAwait(false);
        if (listed is { Messages: 0 })
        {
            await channel.QueueDeleteAsync(topology.HoldingQueueName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else if (listed is not null)
        {
            MessagingLog.HoldingQueueKept(logger, topology.QueueName, topology.HoldingQueueName);
        }
    }

    /// <remarks>
    /// While the exchange is gone, every subscribed message exchange routes straight into the holding queue. The delete
    /// and the declare run to the end even when the bus stops: while the exchange does not exist, the retry queue
    /// dead-letters into nothing, and the broker drops each message that it dead-letters to a missing exchange.
    /// </remarks>
    private async Task RecreateExchangeAsync(IChannel channel, RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        await topology.BindSubscriptionsToQueueAsync(channel, topology.HoldingQueueName, cancellationToken).ConfigureAwait(false);
        await channel.ExchangeDeleteAsync(topology.QueueName, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        await topology.DeclareExchangeAsync(channel, CancellationToken.None).ConfigureAwait(false);
        MessagingLog.ExchangeRecreated(logger, topology.QueueName);
    }

    /// <remarks>
    /// <para>
    /// Once the queue's own exchange routes only into the holding queue, a message that still arrives in the queue was
    /// sent straight to it, so the queue is deleted only after its consumers took every such message. When it does not
    /// become idle in time, the queue keeps its settings and its route back, and a later check tries again.
    /// </para>
    /// <para>
    /// The delete and the declare run to the end even when the bus stops, so a stop never leaves the queue deleted. A
    /// stop or an error from the unbind to the end of the wait, such as a management API that fails or times out, routes
    /// new messages to the queue again before it ends the run, so they do not wait in the holding queue until the next
    /// check, which can be a whole <see cref="RabbitMqTransportOptions.TopologyCheckInterval"/> away.
    /// </para>
    /// </remarks>
    private async Task<bool> TryRecreateQueueAsync(IChannel channel, RabbitMqQueueTopology topology, bool drain, CancellationToken cancellationToken)
    {
        bool idle;
        try
        {
            await channel.QueueUnbindAsync(topology.QueueName, topology.QueueName, string.Empty, arguments: null, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (drain)
            {
                MessagingLog.QueueDrainStarted(logger, topology.QueueName, DrainTimeout.TotalSeconds);
            }

            idle = await WaitUntilQueueIdleAsync(channel, topology, drain ? DrainTimeout : EmptyQueueWait, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await RouteToQueueAgainAsync(topology).ConfigureAwait(false);
            throw;
        }

        if (!idle)
        {
            return false;
        }

        await channel.QueueDeleteAsync(topology.QueueName, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        await topology.DeclareQueueAsync(channel, CancellationToken.None).ConfigureAwait(false);
        MessagingLog.QueueRecreated(logger, topology.QueueName);
        return true;
    }

    /// <remarks>
    /// The management API counts the messages in work, and the ones that wait for their delivery time, some seconds late
    /// (RabbitMQ collects the statistics every five seconds by default), so the queue must still be idle after
    /// <see cref="StatisticsLag"/>: a message that a consumer took just before the check is then counted. A message that is in work when the queue is deleted is still
    /// acknowledged, but a consumer that rejects it can no longer dead-letter it.
    /// </remarks>
    private async Task<bool> WaitUntilQueueIdleAsync(IChannel channel, RabbitMqQueueTopology topology, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = TimestampAfter(timeout);
        while (await WaitUntilQueueEmptyAsync(channel, topology, deadline, cancellationToken).ConfigureAwait(false))
        {
            await Task.Delay(StatisticsLag, timeProvider, cancellationToken).ConfigureAwait(false);
            if (await IsQueueIdleAsync(channel, topology, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (timeProvider.GetTimestamp() >= deadline)
            {
                return false;
            }
        }

        return false;
    }

    private async Task<bool> WaitUntilQueueEmptyAsync(IChannel channel, RabbitMqQueueTopology topology, long deadline, CancellationToken cancellationToken)
    {
        while ((await channel.QueueDeclarePassiveAsync(topology.QueueName, cancellationToken).ConfigureAwait(false)).MessageCount > 0)
        {
            if (timeProvider.GetTimestamp() >= deadline)
            {
                return false;
            }

            await Task.Delay(EmptyQueuePollInterval, timeProvider, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <remarks>
    /// The route back is added before the route into the holding queue goes away, so no message is lost in between. The
    /// holding queue keeps the messages that it took, and the next check of any process moves them into the queue.
    /// </remarks>
    private async Task RouteToQueueAgainAsync(RabbitMqQueueTopology topology)
    {
        var channel = await connection.CreateChannelAsync().ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);
        await channel.QueueBindAsync(topology.QueueName, topology.QueueName, string.Empty).ConfigureAwait(false);
        await channel.QueueUnbindAsync(topology.HoldingQueueName, topology.QueueName, string.Empty, arguments: null).ConfigureAwait(false);
    }

    /// <remarks>
    /// The broker cannot change the arguments of a queue, so a back-off that exists is deleted and declared again.
    /// </remarks>
    private async Task RecordFailedDrainAsync(IChannel channel, RabbitMqQueueTopology topology, DrainBackoff? previous, bool backoffQueueExists, CancellationToken cancellationToken)
    {
        var backoff = DrainBackoff.After(previous, timeProvider.GetUtcNow());
        if (backoffQueueExists)
        {
            await channel.QueueDeleteAsync(topology.DrainBackoffQueueName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await channel.QueueDeclareAsync(topology.DrainBackoffQueueName, durable: true, exclusive: false, autoDelete: false, backoff.ToArguments(), cancellationToken: cancellationToken).ConfigureAwait(false);
        MessagingLog.QueueDrainTimedOut(logger, topology.QueueName, DrainTimeout.TotalSeconds, backoff.RetryDelay.TotalMinutes, topology.DrainBackoffQueueName);
    }

    private long TimestampAfter(TimeSpan delay) =>
        timeProvider.GetTimestamp() + (long)(delay.TotalSeconds * timeProvider.TimestampFrequency);

    private async Task<bool> CanRecreateAsync(IChannel channel, RabbitMqQueueTopology topology, bool exchangeDiffers, bool queueMustBeIdle, CancellationToken cancellationToken)
    {
        if (queueMustBeIdle && !await IsQueueIdleAsync(channel, topology, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return !exchangeDiffers || await IsRetryQueueEmptyAsync(channel, topology, cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// The count of ready messages comes from AMQP, because the management API updates its counts some seconds late. The
    /// count of messages in work, and of messages that wait for their delivery time, exists only in the management API, so
    /// the count of all messages is read there.
    /// </remarks>
    private async Task<bool> IsQueueIdleAsync(IChannel channel, RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        var queue = await channel.QueueDeclarePassiveAsync(topology.QueueName, cancellationToken).ConfigureAwait(false);
        if (queue.MessageCount > 0)
        {
            return false;
        }

        var listed = await managementClient.GetQueueAsync(topology.QueueName, cancellationToken).ConfigureAwait(false);
        return listed is { Messages: 0 };
    }

    private static async Task<bool> IsRetryQueueEmptyAsync(IChannel channel, RabbitMqQueueTopology topology, CancellationToken cancellationToken) =>
        topology.RetryQueueName is not { } retryQueue
        || (await channel.QueueDeclarePassiveAsync(retryQueue, cancellationToken).ConfigureAwait(false)).MessageCount == 0;

    /// <remarks>
    /// <para>
    /// The held messages are older than every message that reaches the queue once its route is back, so most of them
    /// move while the holding queue still takes the new messages, which keeps their order. Only the messages that are
    /// still held when the move stops are moved after the route swap, behind the messages that reach the queue straight.
    /// </para>
    /// <para>
    /// The holding queue keeps taking messages during the move, so each pass moves only as many as it held when the
    /// pass began, and a next pass runs only while the passes shrink: when messages arrive faster than the bus moves
    /// them, more passes would not end. The move also stops after <see cref="MoveBeforeRouteSwapBudget"/>, because the
    /// queue gets new messages only as fast as the bus moves them until the route is back.
    /// </para>
    /// <para>
    /// The queue gets no new message while its route is cut, so a stop or an error during the move routes new messages
    /// to the queue again before it ends the run; the next check moves the messages that are still held.
    /// </para>
    /// </remarks>
    private async Task<int> MoveHeldMessagesBeforeTheRouteSwapAsync(IChannel channel, RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        var moved = 0;
        var lastPass = uint.MaxValue;
        var deadline = TimestampAfter(MoveBeforeRouteSwapBudget);
        try
        {
            while (timeProvider.GetTimestamp() < deadline)
            {
                var held = (await channel.QueueDeclarePassiveAsync(topology.HoldingQueueName, cancellationToken).ConfigureAwait(false)).MessageCount;
                if (held == 0 || held >= lastPass)
                {
                    return moved;
                }

                moved += await MoveHeldMessagesAsync(topology, held, deadline, cancellationToken).ConfigureAwait(false);
                lastPass = held;
            }

            return moved;
        }
        catch (Exception)
        {
            await RouteToQueueAgainAsync(topology).ConfigureAwait(false);
            throw;
        }
    }

    /// <remarks>
    /// Each message is acknowledged in the holding queue only after the broker confirms it in the queue. The publish is
    /// mandatory, so it fails instead of dropping the message when the queue does not exist; the message then stays in
    /// the holding queue for the next check.
    /// </remarks>
    private async Task<int> MoveHeldMessagesAsync(RabbitMqQueueTopology topology, uint limit, long? deadline, CancellationToken cancellationToken)
    {
        var options = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        var channel = await connection.CreateChannelAsync(options, cancellationToken).ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);

        var moved = 0;
        while (moved < limit
            && (deadline is not { } end || timeProvider.GetTimestamp() < end)
            && await channel.BasicGetAsync(topology.HoldingQueueName, autoAck: false, cancellationToken).ConfigureAwait(false) is { } message)
        {
            await channel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: topology.QueueName,
                mandatory: true,
                basicProperties: RabbitMqOutgoingMessages.CopyForRepublish(message.BasicProperties),
                body: message.Body,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await channel.BasicAckAsync(message.DeliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
            moved++;
        }

        return moved;
    }

    /// <summary>
    /// Runs one declare on a channel of its own, because the broker closes the channel when it refuses the declare.
    /// </summary>
    /// <returns><see langword="false"/> when the broker refuses it because the entity exists with other settings.</returns>
    private async Task<bool> DeclaresAsync(Func<IChannel, CancellationToken, Task> declare, CancellationToken cancellationToken)
    {
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);
        return await RabbitMqQueueDeclaration.TryDeclareAsync(channel, declare, cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// The broker refuses the declare of an exclusive queue that another connection holds with <c>405 RESOURCE_LOCKED</c>.
    /// </remarks>
    private async Task<bool> TryTakeLockAsync(RabbitMqQueueTopology topology, CancellationToken cancellationToken)
    {
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var channelScope = channel.ConfigureAwait(false);
        try
        {
            await channel.QueueDeclareAsync(topology.LockQueueName, durable: false, exclusive: true, autoDelete: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == ResourceLocked)
        {
            return false;
        }
    }

    /// <remarks>
    /// A failed release only delays the next re-create: the broker deletes the lock queue when this process's connection
    /// closes, and this process takes the lock again at its next check, because the lock belongs to its connection.
    /// </remarks>
    private async Task ReleaseLockAsync(RabbitMqQueueTopology topology)
    {
        try
        {
            var channel = await connection.CreateChannelAsync().ConfigureAwait(false);
            await using var channelScope = channel.ConfigureAwait(false);
            await channel.QueueDeleteAsync(topology.LockQueueName).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationInterruptedException or ObjectDisposedException)
        {
            MessagingLog.QueueRecreateLockReleaseFailed(logger, exception, topology.QueueName);
        }
    }

    private static Dictionary<string, object?> QuorumArguments() => new() { ["x-queue-type"] = "quorum" };
}
