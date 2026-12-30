using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Queues;
using Vulthil.Messaging.RabbitMq.HealthChecks;
using Vulthil.Messaging.RabbitMq.Logging;
using Vulthil.Messaging.RabbitMq.Publishing;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.Messaging.Transport;

namespace Vulthil.Messaging.RabbitMq.Consumers;

internal sealed class RabbitMqConsumerWorker : IAsyncDisposable
{
    private static readonly TimeSpan InitialResumeDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxResumeDelay = TimeSpan.FromSeconds(30);

    // The broker's clock decides when a message is due, so a delivery can look early when this process's clock is behind.
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);

    private readonly DeliveryDispatcher _dispatcher;
    private readonly QueueDefinition _queueDefinition;
    private readonly IConnection _connection;
    private readonly IChannel _channel;
    private readonly IInternalPublisher _publisher;
    private readonly QueueDispatchPlans _plans;
    private readonly IMessageConfigurationProvider _messageConfigurationProvider;
    private readonly ILogger<RabbitMqConsumerWorker> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly int _channelIndex;
    private readonly string _requestedConsumerTag;
    private readonly Func<CancellationToken, Task> _declareQueueAsync;
    private readonly RabbitMqConsumerChannelStatus _channelStatus;
    private readonly DeliveryDrain _drain = new();
    private readonly Lock _resumeGate = new();
    private readonly Lock _channelStatusGate = new();
    private Task _resuming = Task.CompletedTask;
    private int _earlyDeliveryLogged;

    // RabbitMQ channels must not be used concurrently. Concurrent dispatch (and, on a partitioned queue, the
    // lanes completing in parallel) settles deliveries (ack/nack) and publishes faults and RPC replies on this
    // shared channel, so every channel write is serialized through this gate to avoid interleaved frames. Message
    // processing stays parallel; only the brief settle/publish frames are serialized.
    private readonly SemaphoreSlim _channelGate = new(1, 1);

    // Set under the channel gate when the channel close begins, so a write either finishes before the close or sees
    // the flag: the broker answers a method on a closed channel by closing the connection, and with it every channel.
    private bool _channelClosing;

    private JsonSerializerOptions _jsonOptions => _messageConfigurationProvider.JsonSerializerOptions;

    private string? _consumerTag;

    public RabbitMqConsumerWorker(
        DeliveryDispatcher dispatcher,
        QueueDefinition queue,
        IConnection connection,
        IChannel channel,
        IInternalPublisher publisher,
        QueueDispatchPlans plans,
        IMessageConfigurationProvider messageConfigurationProvider,
        ILogger<RabbitMqConsumerWorker> logger,
        TimeProvider timeProvider,
        int channelIndex,
        string consumerTag,
        Func<CancellationToken, Task> declareQueueAsync,
        RabbitMqConsumerChannelStatus channelStatus)
    {
        _dispatcher = dispatcher;
        _queueDefinition = queue;
        _connection = connection;
        _channel = channel;
        _publisher = publisher;
        _plans = plans;
        _messageConfigurationProvider = messageConfigurationProvider;
        _logger = logger;
        _timeProvider = timeProvider;
        _channelIndex = channelIndex;
        _requestedConsumerTag = consumerTag;
        _declareQueueAsync = declareQueueAsync;
        _channelStatus = channelStatus;
    }

    /// <summary>
    /// Serializes a single channel write. RabbitMQ channels must not be used concurrently, and a partitioned
    /// queue's lanes settle in parallel on the shared channel, so every ack/nack/publish goes through here. The stop
    /// never cancels a channel write, because a delivery that ran must still be settled, so the writes pass
    /// <see cref="CancellationToken.None"/>.
    /// </summary>
    private async Task OnChannelAsync(Func<ValueTask> channelOperation)
    {
        await _channelGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await channelOperation().ConfigureAwait(false);
        }
        finally
        {
            _channelGate.Release();
        }
    }

    private Task AckAsync(BasicDeliverEventArgs ea) => OnChannelAsync(() => _channel.BasicAckAsync(ea.DeliveryTag, false, CancellationToken.None));

    private Task NackAsync(BasicDeliverEventArgs ea) => OnChannelAsync(() => _channel.BasicNackAsync(ea.DeliveryTag, false, requeue: false, CancellationToken.None));

    /// <summary>
    /// Publishes on the shared consumer channel through the channel gate, so a reply or a fault serializes with the
    /// acks and nacks settling other deliveries on this channel. The channel has no publisher confirms, so nothing here
    /// tells whether the broker took the message.
    /// </summary>
    private Task PublishThroughGateAsync(RabbitMqOutgoingMessage message)
        => OnChannelAsync(() => _channel.BasicPublishAsync(message.Exchange, message.RoutingKey, message.Mandatory, message.Properties, message.Body, CancellationToken.None));

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObserveChannel();
        await ConsumeAsync(cancellationToken).ConfigureAwait(false);

        MessagingLog.WorkerStarted(_logger, _queueDefinition.Name, _channelIndex, _queueDefinition.PrefetchCount, _queueDefinition.ConcurrencyLimit);
    }

    /// <remarks>
    /// <para>
    /// The broker closes a channel, but not its connection, when one operation on it fails, for example a fault publish to
    /// an exchange that was deleted. The channel then consumes nothing. Only the client opens it again, after a connection
    /// recovery, and while the connection stays up, no recovery comes. So the worker logs the close and reports the channel
    /// to the bus health check, which then reports the bus as unhealthy and lets an orchestrator restart the process.
    /// </para>
    /// <para>
    /// Only these two events and the stop change the reported state, so a resume after a broker cancel cannot take back a
    /// close. The worker listens to the channel and not to its consumer, because the client tells a consumer about the close
    /// only after the handlers on the channel have ended, and a handler that hangs can be the reason for the close.
    /// </para>
    /// </remarks>
    private void ObserveChannel()
    {
        _channel.ChannelShutdownAsync += OnChannelShutdownAsync;
        if (_channel is IRecoverable recoverable)
        {
            recoverable.RecoveryAsync += OnChannelRecoveredAsync;
        }
    }

    /// <remarks>
    /// A lost connection closes the channel too. That is not reported: the client recovers the connection with its channels,
    /// and the health check of the connection covers the time until then. The client raises this event for one channel after
    /// the other and waits for the handlers on each of them, so the event of a lost connection can come after the recovery,
    /// when the channel is open again.
    /// </remarks>
    private Task OnChannelShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        lock (_channelStatusGate)
        {
            if (_drain.IsStopping || _channel.IsOpen || !_connection.IsOpen)
            {
                return Task.CompletedTask;
            }

            _channelStatus.ReportClosed(_queueDefinition.Name, _channelIndex);
        }

        MessagingLog.ConsumerChannelClosed(_logger, _queueDefinition.Name, _channelIndex, reason.ReplyText);
        return Task.CompletedTask;
    }

    /// <remarks>
    /// The client consumes again before it raises this event, so the broker can already have closed the channel once more.
    /// </remarks>
    private Task OnChannelRecoveredAsync(object sender, AsyncEventArgs eventArgs)
    {
        lock (_channelStatusGate)
        {
            if (!_drain.IsStopping && _channel.IsOpen)
            {
                _channelStatus.ReportOpen(_queueDefinition.Name, _channelIndex);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes back a reported close when the worker stops. The next start opens a new channel and reports it under the same
    /// queue and index, so this runs after the stop began, when the channel's events no longer change the reported state.
    /// </summary>
    private void ForgetReportedClose()
    {
        lock (_channelStatusGate)
        {
            _channelStatus.ReportOpen(_queueDefinition.Name, _channelIndex);
        }
    }

    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        var consumer = new RabbitMqWorkerConsumer(_channel, OnCanceledByBrokerAsync);

        consumer.ReceivedAsync += OnMessageReceivedAsync;

        var consumerTag = await _channel.BasicConsumeAsync(
            queue: _queueDefinition.Name,
            autoAck: false,
            consumerTag: _requestedConsumerTag,
            consumer: consumer,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        Volatile.Write(ref _consumerTag, consumerTag);
    }

    /// <remarks>
    /// The broker cancels the consumer on its own when the queue is deleted, and sends no more deliveries to it. The
    /// channel stays open and the deliveries being handled still settle on it, so the worker declares the queue again
    /// and consumes again on the same channel. It keeps its consumer tag, which the stale binding check counts as this
    /// process's own. The resume runs on its own task, so a declare that waits for its retry does not hold up the
    /// client's dispatch.
    /// </remarks>
    private Task OnCanceledByBrokerAsync()
    {
        Volatile.Write(ref _consumerTag, null);
        lock (_resumeGate)
        {
            if (!_drain.IsStopping)
            {
                MessagingLog.ConsumerCanceledByBroker(_logger, _queueDefinition.Name, _channelIndex);
                _resuming = Task.Run(ResumeConsumingAsync, CancellationToken.None);
            }
        }

        return Task.CompletedTask;
    }

    /// <remarks>
    /// <para>
    /// The broker cancels the consumer before it has deleted the queue, and a bind or a consume on a queue that it still
    /// deletes can make it close the connection, and with it every channel. So the worker waits before the first declare.
    /// </para>
    /// <para>
    /// A failed declare or consume is retried with capped exponential backoff until it succeeds or the worker stops,
    /// because a broker that refuses it now, for example while it restarts, can accept it later.
    /// </para>
    /// <para>
    /// The broker closes the channel, for example, when the queue is deleted again between the declare and the consume.
    /// While it is closed (see <see cref="ObserveChannel"/>), the resume only waits, because a declare or consume on it
    /// would fail at every try.
    /// </para>
    /// </remarks>
    private async Task ResumeConsumingAsync()
    {
        await ForgetCanceledConsumerAsync().ConfigureAwait(false);
        await ResumeConsumingUntilConsumedOrStoppedAsync().ConfigureAwait(false);
    }

    private async Task ForgetCanceledConsumerAsync()
    {
        // The client keeps a consumer that the broker canceled, and consumes it again in every connection recovery. While
        // the queue does not exist, that consume fails the whole recovery each time, so the process would never get its
        // connection back.
        try
        {
            await OnChannelAsync(() => _channelClosing
                ? ValueTask.CompletedTask
                : new ValueTask(_channel.BasicCancelAsync(_requestedConsumerTag, noWait: false, CancellationToken.None))).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The client forgets the consumer before it sends the cancel, and the broker has no consumer left to cancel,
            // so only the resume needs the channel, and it waits for a closed one.
        }
    }

    private async Task ResumeConsumingUntilConsumedOrStoppedAsync()
    {
        var retryDelay = InitialResumeDelay;
        while (await TryWaitBeforeResumeAsync(retryDelay).ConfigureAwait(false))
        {
            retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxResumeDelay.Ticks));
            if (!_channel.IsOpen)
            {
                continue;
            }

            try
            {
                await _declareQueueAsync(_drain.Stopping).ConfigureAwait(false);
                if (await TryConsumeAgainAsync().ConfigureAwait(false))
                {
                    MessagingLog.ConsumerResumed(_logger, _queueDefinition.Name, _channelIndex);
                }

                return;
            }
            catch (OperationCanceledException) when (_drain.Stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (!_channel.IsOpen)
            {
                // The channel's shutdown event already logged the close, with the broker's reason.
            }
            catch (Exception exception)
            {
                MessagingLog.ConsumerResumeFailed(_logger, exception, _queueDefinition.Name, _channelIndex, retryDelay.TotalSeconds);
            }
        }
    }

    /// <remarks>
    /// The check and the consume run under the channel gate, and the stop cancels the consumer under the same gate after
    /// the stop began: a consume either runs first, so the stop cancels it, or sees the stop and does not run.
    /// </remarks>
    private async Task<bool> TryConsumeAgainAsync()
    {
        var consumed = false;
        await OnChannelAsync(async ValueTask () =>
        {
            if (_drain.IsStopping || _channelClosing)
            {
                return;
            }

            await ConsumeAsync(CancellationToken.None).ConfigureAwait(false);
            consumed = true;
        }).ConfigureAwait(false);

        return consumed;
    }

    private async Task<bool> TryWaitBeforeResumeAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, _drain.Stopping).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Waits for a resume that a broker cancel started. Every wait of the resume ends when the stop is signaled, and the
    /// resume must end before the stop cancels the consumer and closes the channel that it consumes on.
    /// </summary>
    private Task WaitForResumeAsync()
    {
        lock (_resumeGate)
        {
            return _resuming;
        }
    }

    /// <remarks>
    /// Every delivery is counted by the <see cref="DeliveryDrain"/> until it has finished, so the stop waits for it. A
    /// delivery that arrives after the stop began does not start (see <see cref="ReturnUnstartedDeliveryAsync"/>).
    /// </remarks>
    private async Task OnMessageReceivedAsync(object sender, BasicDeliverEventArgs ea)
    {
        if (!_drain.TryEnter())
        {
            await ReturnUnstartedDeliveryAsync(ea).ConfigureAwait(false);
            return;
        }

        var stillRunning = Task.CompletedTask;
        try
        {
            stillRunning = await ReceiveAsync(ea).ConfigureAwait(false);
        }
        finally
        {
            ExitDrainWhenFinished(stillRunning);
        }
    }

    /// <summary>
    /// Prepares an admitted delivery and processes it. Returns the work that still runs after the receive callback
    /// returns: the lane work on a partitioned queue, otherwise a completed task.
    /// </summary>
    /// <remarks>
    /// On a partitioned queue dispatch is ordered (single channel, dispatch concurrency 1): each delivery is assigned
    /// to its partition lane in arrival order and the callback returns so the next delivery is laned in order, while
    /// processing/retry/ack run on the lane with a deferred ack — giving cross-key parallelism bounded by
    /// <c>PrefetchCount</c> while preserving per-key order. A non-partitioned type sharing a partitioned queue still
    /// runs off the receive loop so it does not block ordered dispatch.
    /// </remarks>
    private async Task<Task> ReceiveAsync(BasicDeliverEventArgs ea)
    {
        var prepared = await TryPrepareAsync(ea).ConfigureAwait(false);
        if (prepared is null)
        {
            return Task.CompletedTask;
        }

        try
        {
            WarnWhenDeliveredEarly(ea);
            if (_plans.IsPartitioned)
            {
                return StartPartitionedProcessing(prepared);
            }
        }
        catch (Exception exception) when (!ea.CancellationToken.IsCancellationRequested)
        {
            await RejectUnprocessableAsync(ea, prepared.DiagnosticTypeName, exception).ConfigureAwait(false);
            return Task.CompletedTask;
        }

        await ProcessAsync(prepared).ConfigureAwait(false);
        return Task.CompletedTask;
    }

    /// <remarks>
    /// The publisher does not know the type of the queue, so only the consumer can see that a message came too early. The
    /// queue would deliver it early again after a requeue, so the worker processes it and logs one warning.
    /// </remarks>
    private void WarnWhenDeliveredEarly(BasicDeliverEventArgs ea)
    {
        if (RabbitMqConstants.GetDeliveryTime(ea.BasicProperties.Headers) is not { } deliveryTime)
        {
            return;
        }

        var early = deliveryTime - _timeProvider.GetUtcNow();
        if (early > ClockTolerance && Interlocked.Exchange(ref _earlyDeliveryLogged, 1) == 0)
        {
            MessagingLog.DeliveredBeforeDeliveryTime(_logger, _queueDefinition.Name, early.TotalSeconds, _channelIndex);
        }
    }

    private void ExitDrainWhenFinished(Task work)
    {
        if (work.IsCompleted)
        {
            _drain.Exit();
            return;
        }

        _ = work.ContinueWith(
            static (_, drain) => ((DeliveryDrain)drain!).Exit(),
            _drain,
            CancellationToken.None,
            TaskContinuationOptions.DenyChildAttach,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Hands back a delivery that arrives after the stop began, without processing it. On a single active consumer
    /// queue it stays unsettled: the consumer stays active until its channel closes, so a requeue would come straight
    /// back to it, while the close returns the delivery to its place in the queue. On another queue the stop cancels
    /// the consumer, so a requeue lets another consumer take the delivery at once, unless the channel close began: the
    /// close returns the delivery too, and no write may follow it.
    /// </summary>
    private async Task ReturnUnstartedDeliveryAsync(BasicDeliverEventArgs ea)
    {
        if (_plans.UsesSingleActiveConsumer)
        {
            return;
        }

        try
        {
            await OnChannelAsync(() => _channelClosing
                ? ValueTask.CompletedTask
                : _channel.BasicNackAsync(ea.DeliveryTag, false, requeue: true, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationInterruptedException or ObjectDisposedException)
        {
            // The channel is closing, and the close returns the delivery to the queue.
        }
    }

    /// <summary>
    /// Starts processing a delivery on a partitioned queue: on its partition's lane when its message type is
    /// partitioned and the delivery has a key, otherwise at once. Reading the key builds a context from the delivery's
    /// metadata, so it throws on metadata the worker cannot parse.
    /// </summary>
    private Task StartPartitionedProcessing(PreparedDelivery prepared)
    {
        if (prepared.Plan.Partition is not { } partition)
        {
            return ProcessAsync(prepared);
        }

        var key = partition.ExtractKey(prepared.Message, prepared.Delivery, prepared.Envelope);
        return string.IsNullOrEmpty(key)
            ? ProcessAsync(prepared)
            : partition.Partitioner.RunSequentialAsync(key, () => ProcessLanedAsync(prepared));
    }

    /// <summary>
    /// Processes a laned delivery when its turn comes, unless the stop began first. A delivery that did not start stays
    /// unsettled: a partitioned queue has a single active consumer, so the channel close returns it to the queue ahead
    /// of the later deliveries of its key, which do not start either, and the next consumer processes them in order.
    /// </summary>
    private Task ProcessLanedAsync(PreparedDelivery prepared)
        => _drain.IsStopping ? Task.CompletedTask : ProcessAsync(prepared);

    /// <summary>
    /// Dispatches a prepared delivery (see <see cref="DispatchAsync"/>) and settles it: ack it, nack it for
    /// dead-lettering, or leave it unsettled when shutdown ended the delivery, so the broker delivers it again. A
    /// delayed-retry re-delivery dispatches only the handlers it names. A dispatch that throws instead of returning an
    /// outcome — for example on metadata the worker cannot parse — rejects the delivery (see
    /// <see cref="RejectUnprocessableAsync"/>).
    /// </summary>
    /// <remarks>
    /// The delivery ends when its channel shuts down or at the stop deadline, whichever comes first; the stop itself
    /// lets a running delivery finish.
    /// </remarks>
    private async Task ProcessAsync(PreparedDelivery prepared)
    {
        var ea = prepared.Delivery;
        using var activity = StartReceiveActivity(ea, prepared.DiagnosticTypeName);
        var pending = ResolvePendingHandlers(prepared.Plan, ea);
        if (pending.Count == 0)
        {
            await AckAsync(ea).ConfigureAwait(false);
            return;
        }

        using var deliveryEnd = CancellationTokenSource.CreateLinkedTokenSource(ea.CancellationToken, _drain.Deadline);
        DeliverySettlement settlement;
        try
        {
            using (MessagingLog.BeginDelivery(_logger, _queueDefinition.Name, ea.RoutingKey, prepared.DiagnosticTypeName))
            {
                settlement = await DispatchAsync(pending, prepared, deliveryEnd, activity).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!deliveryEnd.IsCancellationRequested)
        {
            activity?.AddException(exception);
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            await RejectUnprocessableAsync(ea, prepared.DiagnosticTypeName, exception).ConfigureAwait(false);
            return;
        }

        switch (settlement)
        {
            case DeliverySettlement.Acknowledge:
                await AckAsync(ea).ConfigureAwait(false);
                break;
            case DeliverySettlement.DeadLetter:
                await NackAsync(ea).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// Runs the handlers through the <see cref="DeliveryDispatcher"/> and returns how to settle the delivery. For a
    /// delayed retry it publishes a copy of the delivery to the retry queue (see
    /// <see cref="RabbitMqOutgoingMessages.Retry"/>), and returns <see cref="DeliverySettlement.Acknowledge"/> only after
    /// the broker confirmed the copy, so the message is always in one of the two queues.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The copy goes out on a channel of the publisher, which has publisher confirms. A publish to an exchange that does
    /// not exist closes its channel, so on the consumer channel it would also end the consumer. The handlers have
    /// finished and hold no publish channel at that point, so the wait for a free one cannot block itself.
    /// </para>
    /// <para>
    /// When the delivery ends during the publish, nobody knows whether the broker stored the copy. The delivery stays
    /// unsettled then: the message can arrive twice, but it is not lost.
    /// </para>
    /// </remarks>
    private async Task<DeliverySettlement> DispatchAsync(
        List<DeliveryHandler> pending,
        PreparedDelivery prepared,
        CancellationTokenSource deliveryEnd,
        Activity? activity)
    {
        var ea = prepared.Delivery;
        var port = new DeliveryPort(this, prepared, deliveryEnd, RabbitMqConstants.GetRetryCount(ea.BasicProperties.Headers), !_plans.IsPartitioned);
        var outcome = await _dispatcher.DispatchAsync(pending, prepared.Message, port).ConfigureAwait(false);
        RecordOutcome(activity, outcome);
        if (outcome.Settlement != DeliverySettlement.RedeliverLater)
        {
            return outcome.Settlement;
        }

        try
        {
            var retryCopy = RabbitMqOutgoingMessages.Retry(
                ea, _queueDefinition.Name, outcome.RedeliveryRetryCount, outcome.RedeliveryHandlerIdentities, outcome.RedeliveryDelay);
            await _publisher.InternalSendAsync(retryCopy, deliveryEnd.Token).ConfigureAwait(false);
            return DeliverySettlement.Acknowledge;
        }
        catch (Exception) when (deliveryEnd.IsCancellationRequested)
        {
            return DeliverySettlement.Abandon;
        }
        catch (Exception exception) when (RabbitMqQueueTopology.ResolveDeadLetter(_queueDefinition) is not null)
        {
            MessagingLog.RetryCopyDeadLettered(_logger, exception, _queueDefinition.Name, prepared.DiagnosticTypeName, ea.RoutingKey);
            return DeliverySettlement.DeadLetter;
        }
        catch (Exception exception)
        {
            MessagingLog.RetryCopyRetriedInProcess(_logger, exception, _queueDefinition.Name, prepared.DiagnosticTypeName, ea.RoutingKey);
            return await RetryInProcessAsync(outcome, prepared, deliveryEnd, activity).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the retries that a delivery has left in this process, as an in-memory policy does: with the same wait, the
    /// same handlers and the same retry budget as the retry copy that the broker did not store.
    /// </summary>
    /// <remarks>
    /// This is for a queue without a dead-letter queue. A nack without requeue would lose a message that has retries left,
    /// and a requeue would bring it back at once and in the same round, so the retries would never end.
    /// </remarks>
    private async Task<DeliverySettlement> RetryInProcessAsync(
        DeliveryOutcome failed,
        PreparedDelivery prepared,
        CancellationTokenSource deliveryEnd,
        Activity? activity)
    {
        var port = new DeliveryPort(this, prepared, deliveryEnd, failed.RedeliveryRetryCount, canRedeliverLater: false);
        try
        {
            await port.WaitBeforeRetryAsync(failed.RedeliveryDelay).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deliveryEnd.IsCancellationRequested)
        {
            return DeliverySettlement.Abandon;
        }

        var retrying = prepared.Plan.Handlers.Where(handler => failed.RedeliveryHandlerIdentities.Contains(handler.Identity)).ToList();
        var outcome = await _dispatcher.DispatchAsync(retrying, prepared.Message, port).ConfigureAwait(false);
        RecordOutcome(activity, outcome);
        return outcome.Settlement;
    }

    /// <summary>
    /// Rejects a delivery whose processing failed outside its consumers, for example on a header or an envelope field
    /// the worker cannot parse. Like a body the worker cannot deserialize, the delivery is logged and nacked without
    /// requeue: left unsettled, it would hold its prefetch slot and fail the same way after every restart. The callers
    /// let a failure during shutdown propagate instead, so the broker delivers that delivery again.
    /// </summary>
    private async Task RejectUnprocessableAsync(BasicDeliverEventArgs ea, string messageTypeName, Exception exception)
    {
        MessagingLog.UnprocessableDelivery(_logger, exception, _queueDefinition.Name, messageTypeName, ea.RoutingKey);
        await NackAsync(ea).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the handlers this delivery dispatches. A first delivery (no retry-handlers header) runs the
    /// full plan; a delayed-retry re-delivery carries the identities of the handlers that failed and runs only
    /// those. Identities that no longer match a registered handler (the consumer was renamed or removed since
    /// the re-publish) are logged and skipped; when none remain the caller acks the delivery without dispatch.
    /// </summary>
    private List<DeliveryHandler> ResolvePendingHandlers(RabbitMqPlan plan, BasicDeliverEventArgs ea)
    {
        var identities = RabbitMqConstants.GetRetryHandlerIdentities(ea.BasicProperties.Headers);
        if (identities is null)
        {
            return [.. plan.Handlers];
        }

        var requested = new HashSet<string>(identities, StringComparer.Ordinal);
        var pending = plan.Handlers.Where(handler => requested.Contains(handler.Identity)).ToList();

        var missing = requested.Except(pending.Select(static handler => handler.Identity), StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            MessagingLog.RetryHandlersMissing(_logger, _queueDefinition.Name, string.Join(", ", missing));
        }

        return pending;
    }

    /// <summary>
    /// Records every failed attempt of the delivery on its receive activity, and sets the activity's status: OK when
    /// the delivery is acknowledged, an error when it is dead-lettered or re-published for a retry.
    /// </summary>
    private static void RecordOutcome(Activity? activity, DeliveryOutcome outcome)
    {
        if (activity is null)
        {
            return;
        }

        foreach (var failure in outcome.Failures)
        {
            activity.AddException(failure);
        }

        switch (outcome.Settlement)
        {
            case DeliverySettlement.Acknowledge:
                activity.SetStatus(ActivityStatusCode.Ok);
                break;
            case DeliverySettlement.DeadLetter:
            case DeliverySettlement.RedeliverLater:
                activity.SetStatus(ActivityStatusCode.Error, outcome.Failures[^1].Message);
                break;
        }
    }

    private Activity? StartReceiveActivity(BasicDeliverEventArgs ea, string messageTypeName)
    {
        var activity = RabbitMqTelemetry.ActivitySource.StartActivity(
            $"{_queueDefinition.Name} receive",
            ActivityKind.Consumer);

        if (activity is not null)
        {
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingSystem, RabbitMqTelemetry.SystemValue);
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingOperation, "receive");
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingDestination, _queueDefinition.Name);
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingRoutingKey, ea.RoutingKey);
            activity.SetTag(RabbitMqTelemetry.Tags.MessageType, messageTypeName);
            activity.SetTag(RabbitMqTelemetry.Tags.QueueName, _queueDefinition.Name);
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingMessageId, ea.BasicProperties.MessageId);
            activity.SetTag(RabbitMqTelemetry.Tags.MessagingCorrelationId, ea.BasicProperties.CorrelationId);
            activity.SetTag(RabbitMqTelemetry.Tags.RetryCount, RabbitMqConstants.GetRetryCount(ea.BasicProperties.Headers));
        }

        return activity;
    }

    /// <summary>
    /// Publishes the fault of a consumer that failed for good (see
    /// <see cref="RabbitMqOutgoingMessages.Fault{TMessage}"/>), so a subscriber can deserialize it as
    /// <see cref="Fault{TMessage}"/> of the faulted message type. Publishing is best-effort: a failure to publish the
    /// fault is logged and never disrupts settling the original delivery.
    /// </summary>
    private async Task PublishFaultAsync<TMessage>(Fault<TMessage> fault, PreparedDelivery prepared)
        where TMessage : notnull
    {
        var faultExchangeName = _messageConfigurationProvider.FaultExchangeName;
        try
        {
            var faultMessage = RabbitMqOutgoingMessages.Fault(fault, prepared.Envelope?.Message, prepared.Delivery, faultExchangeName, prepared.DiagnosticTypeName, _jsonOptions);
            await PublishThroughGateAsync(faultMessage).ConfigureAwait(false);
        }
        catch (Exception faultEx)
        {
            var (exchange, routingKey) = RabbitMqOutgoingMessages.ResolveFaultRoute(
                fault.OriginalContext.FaultAddress, faultExchangeName, prepared.DiagnosticTypeName);
            MessagingLog.FaultPublishFailed(_logger, faultEx, exchange, routingKey);
        }
    }

    /// <summary>
    /// Publishes a request consumer's reply (see <see cref="RabbitMqOutgoingMessages.Reply"/>). A request without a
    /// <c>ReplyTo</c> gets no reply.
    /// </summary>
    private Task SendReplyAsync(MessageEnvelope reply, BasicDeliverEventArgs ea)
        => RabbitMqOutgoingMessages.Reply(reply, ea, _jsonOptions) is { } replyMessage
            ? PublishThroughGateAsync(replyMessage)
            : Task.CompletedTask;

    /// <summary>
    /// Parses the envelope, resolves the execution plan, and deserializes the message. Settles the delivery
    /// itself for terminal cases — no plan matches, or a poison/undeserializable body — by nacking it without
    /// requeue, and returns <see langword="null"/> in those cases. Otherwise returns the prepared delivery for dispatch.
    /// </summary>
    /// <remarks>
    /// A delivery with no plan is nacked rather than acked, so the queue's dead-letter queue keeps it when the queue
    /// has one: in a rolling deploy an instance that does not know the type yet gets a share of the new messages, and
    /// a requeue would hand them straight back to it. A queue without a dead-letter queue discards the delivery.
    /// </remarks>
    private async Task<PreparedDelivery?> TryPrepareAsync(BasicDeliverEventArgs ea)
    {
        var typeName = ea.BasicProperties.Type ?? ea.Exchange;
        try
        {
            var envelope = ReadEnvelope(ea.Body, _jsonOptions);
            typeName = envelope?.MessageType.AbsoluteUri ?? typeName;

            var plan = envelope is not null
                ? _plans.GetPlanByUrn(envelope.MessageType)
                : _plans.GetPlan(typeName);

            if (plan is not null)
            {
                var message = (envelope is not null
                    ? envelope.Message.Deserialize(plan.MessageType.Type, _jsonOptions)
                    : JsonSerializer.Deserialize(ea.Body.Span, plan.MessageType.Type, _jsonOptions))
                    ?? throw new JsonException("Deserializer returned null.");
                return new PreparedDelivery(ea, plan, message, envelope, typeName);
            }
        }
        catch (Exception exception) when (!ea.CancellationToken.IsCancellationRequested)
        {
            // The constructors and the converters of the application run here, so any exception can come out, not only a
            // JsonException. A delivery that stays unsettled holds its prefetch slot until the channel closes, and the queue
            // stops when every slot is held.
            MessagingLog.PoisonMessage(_logger, exception, _queueDefinition.Name, typeName, ea.RoutingKey);
            await NackAsync(ea).ConfigureAwait(false);
            return null;
        }

        MessagingLog.NoExecutionPlan(_logger, _queueDefinition.Name, typeName, ea.RoutingKey);
        await NackAsync(ea).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Reads the body as a <see cref="MessageEnvelope"/>. Returns <see langword="null"/> when the body is not
    /// envelope-shaped — the caller then takes the bare-JSON path. Throws for an envelope that cannot be read.
    /// </summary>
    private static MessageEnvelope? ReadEnvelope(ReadOnlyMemory<byte> body, JsonSerializerOptions options)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(body.Span, options);
            return envelope is { MessageType.IsAbsoluteUri: true, Message.ValueKind: not JsonValueKind.Undefined } ? envelope : null;
        }
        catch (Exception) when (!IsEnvelope(body, options))
        {
            // Only a body that is not an envelope may take the bare-JSON path. That path would read an envelope as the
            // message itself, and the consumer would get a message without its values.
            return null;
        }
    }

    private static bool IsEnvelope(ReadOnlyMemory<byte> body, JsonSerializerOptions options)
    {
        try
        {
            // A bare message can share field names with the envelope, also a messageType that is not a URI.
            return JsonSerializer.Deserialize<JsonElement>(body.Span, options) is { ValueKind: JsonValueKind.Object } json
                && json.TryGetProperty("message", out _)
                && json.TryGetProperty("messageType", out var messageType)
                && messageType.ValueKind == JsonValueKind.String
                && Uri.TryCreate(messageType.GetString(), UriKind.Absolute, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Marks the worker as stopping, so it starts no new delivery. The bus marks every worker before it stops any of
    /// them: when one channel of a single active consumer queue closes, the broker can make a sibling channel of the
    /// same process the active consumer, and that channel must not start the deliveries it then gets.
    /// </summary>
    public void BeginStop() => _drain.BeginStop();

    /// <summary>
    /// Stops the worker: it starts no new delivery, waits for the deliveries being handled until
    /// <paramref name="stopDeadline"/> fires, and closes the channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On a single active consumer queue (every partitioned queue is one) the consumer is not canceled: a cancel makes
    /// the broker hand the queue to the next consumer at once, while this one still holds unsettled deliveries, so
    /// the next consumer could process a later message before an earlier one. The channel close instead returns every
    /// unsettled delivery to its place in the queue before the broker activates the next consumer. On any other queue
    /// the consumer is canceled first, so the broker sends no more deliveries to this channel.
    /// </para>
    /// <para>
    /// The channel closes only after the drain, so the handlers that run keep an open channel to settle on. At the
    /// deadline their tokens are canceled, and the stop returns without waiting for them: the channel closes in the
    /// background after the last one, because closing a channel while a handler runs can block the connection that
    /// every channel shares. A delivery that stays unsettled is delivered again.
    /// </para>
    /// <para>
    /// A failed cancel never skips the channel close; the failure is thrown after the close. A cancel that fails because
    /// its channel closed is no failure of the stop (see <see cref="ConsumerEndedWithItsChannel"/>).
    /// </para>
    /// </remarks>
    public async Task StopAsync(CancellationToken stopDeadline)
    {
        var drained = _drain.BeginStop();
        ForgetReportedClose();
        await _drain.SignalStoppingAsync().ConfigureAwait(false);
        await WaitForResumeAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var cancelFailure = _plans.UsesSingleActiveConsumer ? null : await TryCancelConsumerAsync().ConfigureAwait(false);

        await drained.WaitAsync(stopDeadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Exception? closeFailure = null;
        if (drained.IsCompleted)
        {
            closeFailure = await TryCloseChannelAsync().ConfigureAwait(false);
        }
        else
        {
            MessagingLog.StopDeadlineReached(_logger, _queueDefinition.Name, _channelIndex, _drain.ActiveCount);
            await _drain.SignalDeadlineAsync().ConfigureAwait(false);
            _ = CloseChannelAfterDrainAsync(drained);
        }

        ThrowIfFailed(cancelFailure, closeFailure);
    }

    /// <summary>
    /// Stops the worker without waiting for the deliveries being handled (see <see cref="StopAsync"/>).
    /// </summary>
    public ValueTask DisposeAsync() => new(StopAsync(new CancellationToken(canceled: true)));

    /// <remarks>
    /// A consumer that the broker canceled has no tag left, so the stop does not cancel it again. The stop also cancels on
    /// a closed channel: the client forgets the consumer before it sends the cancel, so a connection recovery during the
    /// stop opens the channel without it.
    /// </remarks>
    private async Task<Exception?> TryCancelConsumerAsync()
    {
        try
        {
            await OnChannelAsync(() => Volatile.Read(ref _consumerTag) is { Length: > 0 } consumerTag
                ? new ValueTask(_channel.BasicCancelAsync(consumerTag, noWait: false, CancellationToken.None))
                : ValueTask.CompletedTask).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (ConsumerEndedWithItsChannel(exception))
        {
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    /// <summary>
    /// Tells whether a cancel failed because its channel closed. The broker removes the consumer with the channel and
    /// returns its unsettled deliveries to the queue, so no consumer is left to cancel.
    /// </summary>
    /// <remarks>
    /// The client throws an <see cref="AlreadyClosedException"/> when the channel closed before the cancel, its base type
    /// <see cref="OperationInterruptedException"/> when it closed while the cancel waited for its answer, and an
    /// <see cref="ObjectDisposedException"/> when the channel is disposed. These count also when the channel is open,
    /// because a connection recovery can have opened it again since. Any other exception counts only on a closed channel.
    /// </remarks>
    private bool ConsumerEndedWithItsChannel(Exception cancelFailure)
        => cancelFailure is OperationInterruptedException or ObjectDisposedException || !_channel.IsOpen;

    private async Task CloseChannelAfterDrainAsync(Task drain)
    {
        // The work that outlived the stop deadline settles its deliveries on this channel, so the close waits for it.
        // The stop that started this close has already returned, so a failure can only be logged.
        await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (await TryCloseChannelAsync().ConfigureAwait(false) is { } failure)
        {
            MessagingLog.ChannelCloseFailed(_logger, failure, _queueDefinition.Name, _channelIndex);
        }
    }

    private async Task<Exception?> TryCloseChannelAsync()
    {
        try
        {
            await OnChannelAsync(MarkChannelClosing).ConfigureAwait(false);
            await _channel.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (ObjectDisposedException)
        {
            // AutoRecovery already disposed the channel.
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            // The drain has finished, so no delivery waits on the gate or holds a token linked to the drain's sources.
            _channelGate.Dispose();
            _drain.Dispose();
        }
    }

    private ValueTask MarkChannelClosing()
    {
        _channelClosing = true;
        return ValueTask.CompletedTask;
    }

    private static void ThrowIfFailed(Exception? cancelFailure, Exception? closeFailure)
    {
        if (cancelFailure is not null && closeFailure is not null)
        {
            throw new AggregateException(cancelFailure, closeFailure);
        }

        if ((cancelFailure ?? closeFailure) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    private sealed record PreparedDelivery(BasicDeliverEventArgs Delivery, RabbitMqPlan Plan, object Message, MessageEnvelope? Envelope, string DiagnosticTypeName);

    /// <summary>
    /// The worker's <see cref="IDeliveryPort"/> for one delivery. The round is the one in the delivery's
    /// <c>x-retry-count</c> header, or the next one when the broker did not store the retry copy. The delivery ends
    /// through <paramref name="deliveryEnd"/>: when its channel shuts down, at the stop deadline, or when the stop ends an
    /// in-process retry wait. A failed handler goes back through the retry queue, unless the queue is partitioned, because
    /// a partitioned queue keeps its order by retrying in-process, or the broker did not store the retry copy.
    /// </summary>
    private sealed class DeliveryPort(
        RabbitMqConsumerWorker worker,
        PreparedDelivery prepared,
        CancellationTokenSource deliveryEnd,
        int retryCount,
        bool canRedeliverLater) : IDeliveryPort
    {
        private readonly RabbitMqConsumerWorker _worker = worker;
        private readonly PreparedDelivery _prepared = prepared;

        public int RetryCount { get; } = retryCount;

        public CancellationToken CancellationToken => deliveryEnd.Token;

        public bool CanRedeliverLater { get; } = canRedeliverLater;

        public MessageContext<TMessage> CreateContext<TMessage>(TMessage message, IServiceProvider services, int retryCount)
            where TMessage : notnull
        {
            var context = MessageContextFactory.CreateContext(
                message,
                _prepared.Delivery,
                _prepared.Envelope,
                services.GetRequiredService<IPublisher>(),
                services.GetRequiredService<ISendEndpointProvider>(),
                CancellationToken);

            // The delivery's header holds the round it arrived at; an in-memory retry runs later rounds on the same delivery.
            return context with { RetryCount = retryCount };
        }

        /// <remarks>
        /// The stop ends the wait at once, and with it the delivery: the delivery's token is canceled, so the
        /// dispatcher abandons the delivery and leaves it unsettled. The channel close then returns it to the queue,
        /// on a single active consumer queue to its place, ahead of the later deliveries.
        /// </remarks>
        public async Task WaitBeforeRetryAsync(TimeSpan delay)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, _worker._drain.Stopping);
            try
            {
                wait.Token.ThrowIfCancellationRequested();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _worker._timeProvider, wait.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_worker._drain.Stopping.IsCancellationRequested)
            {
                await deliveryEnd.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        public Task PublishFaultAsync<TMessage>(Fault<TMessage> fault)
            where TMessage : notnull
            => _worker.PublishFaultAsync(fault, _prepared);

        public Task SendReplyAsync(MessageEnvelope reply) => _worker.SendReplyAsync(reply, _prepared.Delivery);
    }
}
