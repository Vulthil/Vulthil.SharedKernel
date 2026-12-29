using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Vulthil.SharedKernel.Outbox;

/// <summary>
/// Runs one relay cycle — claim a batch, dispatch each message, record the outcomes — inside one relay unit of the
/// store (see <see cref="IOutboxStore.RunRelayUnitAsync{TResult}"/>). It owns the dispatch rules:
/// <list type="bullet">
/// <item><description>Every pending message is claimed, whatever its retry count. A message can be at or above
/// <see cref="OutboxProcessingOptions.MaxRetries"/> and still pending when that limit was lowered. It gets one more
/// attempt, because only a recorded failure dead-letters a message.</description></item>
/// <item><description>Each message goes to the <see cref="IOutboxDispatcher"/> that handles its destination.</description></item>
/// <item><description>In sequence, a message is dispatched in the relay's own scope as a step of the unit (see
/// <see cref="IOutboxRelayUnit.RunStepAsync"/>), so a handler's writes and its transactional publishes join the relay
/// transaction and commit with the batch, and a failed handler's work is undone without ending the transaction.</description></item>
/// <item><description>With <see cref="OutboxProcessingOptions.EnableParallelPublishing"/>, each message is dispatched in its
/// own scope, so handlers never share the relay's <c>DbContext</c>, and at most
/// <see cref="OutboxProcessingOptions.MaxDegreeOfParallelism"/> dispatches run at once.</description></item>
/// <item><description>A failed dispatch never stops the batch: its error is recorded and the message is retried by a later
/// cycle.</description></item>
/// <item><description>A dispatch that ends the relay transaction (see <see cref="OutboxTransactionEndedException"/>) stops
/// the batch: the store abandons the unit, a unit of its own records the failure of that message, and a later cycle relays
/// the others again.</description></item>
/// </list>
/// </summary>
internal sealed class OutboxRelayCycle(
    IOutboxStore store,
    IServiceProvider serviceProvider,
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxProcessingOptions> options,
    ILogger<OutboxRelayCycle> logger)
{
    private const int NoRetryLimit = int.MaxValue;

    internal async Task<OutboxRelayCycleResult> RunAsync(CancellationToken cancellationToken)
    {
        var cycle = await RunUnitAsync(cancellationToken).ConfigureAwait(false);

        // Counted only after the store commits the unit: a run that its execution strategy retries records the same
        // dead letters again, and the dead letters of a run that never commits are rolled back.
        if (cycle.DeadLettered > 0)
        {
            OutboxTelemetry.DeadLettered.Add(cycle.DeadLettered);
        }

        return cycle;
    }

    private async Task<OutboxRelayCycleResult> RunUnitAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<OutboxMessageData> batch = [];
        try
        {
            return await store.RunRelayUnitAsync(
                async (unit, token) =>
                {
                    batch = await unit.ClaimAsync(options.Value.BatchSize, NoRetryLimit, token).ConfigureAwait(false);
                    return await RelayAsync(unit, batch, token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OutboxTransactionEndedException exception) when (exception.Failure is { } failure)
        {
            var deadLetteredIds = await RecordAloneAsync(failure, cancellationToken).ConfigureAwait(false);
            return new OutboxRelayCycleResult(batch.Count, Relayed: 0, deadLetteredIds.Count);
        }
    }

    /// <summary>
    /// Records one failure in a unit of its own, after the unit that dispatched the message was abandoned.
    /// </summary>
    private Task<IReadOnlyList<Guid>> RecordAloneAsync(OutboxMessageFailure failure, CancellationToken cancellationToken) =>
        store.RunRelayUnitAsync(
            (unit, token) => unit.RecordAsync([], [failure], options.Value.MaxRetries, token),
            cancellationToken);

    private async Task<OutboxRelayCycleResult> RelayAsync(IOutboxRelayUnit unit, IReadOnlyList<OutboxMessageData> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return new OutboxRelayCycleResult(Claimed: 0, Relayed: 0);
        }

        var settings = options.Value;
        var errors = settings.EnableParallelPublishing
            ? await DispatchInParallelAsync(batch, settings.MaxDegreeOfParallelism, cancellationToken).ConfigureAwait(false)
            : await DispatchInSequenceAsync(unit, batch, cancellationToken).ConfigureAwait(false);

        var relayedIds = new List<Guid>(batch.Count);
        var failures = new List<OutboxMessageFailure>();
        for (var index = 0; index < batch.Count; index++)
        {
            if (errors[index] is { } error)
            {
                failures.Add(new OutboxMessageFailure(batch[index].Id, error));
            }
            else
            {
                relayedIds.Add(batch[index].Id);
            }
        }

        var deadLetteredIds = await unit.RecordAsync(relayedIds, failures, settings.MaxRetries, cancellationToken).ConfigureAwait(false);
        return new OutboxRelayCycleResult(batch.Count, relayedIds.Count, deadLetteredIds.Count);
    }

    private async Task<string?[]> DispatchInSequenceAsync(IOutboxRelayUnit unit, IReadOnlyList<OutboxMessageData> batch, CancellationToken cancellationToken)
    {
        var errors = new string?[batch.Count];
        for (var index = 0; index < batch.Count; index++)
        {
            errors[index] = await DispatchAsync(serviceProvider, batch[index], unit, cancellationToken).ConfigureAwait(false);
        }

        return errors;
    }

    private async Task<string?[]> DispatchInParallelAsync(IReadOnlyList<OutboxMessageData> batch, int maxDegreeOfParallelism, CancellationToken cancellationToken)
    {
        using var throttle = new SemaphoreSlim(maxDegreeOfParallelism);
        return await Task.WhenAll(batch.Select(message => DispatchInOwnScopeAsync(message, throttle, cancellationToken))).ConfigureAwait(false);
    }

    private async Task<string?> DispatchInOwnScopeAsync(OutboxMessageData message, SemaphoreSlim throttle, CancellationToken cancellationToken)
    {
        await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var scope = scopeFactory.CreateAsyncScope();
            await using var _ = scope.ConfigureAwait(false);
            return await DispatchAsync(scope.ServiceProvider, message, unit: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            throttle.Release();
        }
    }

    /// <summary>
    /// Dispatches one message and returns <see langword="null"/> when it was delivered, or the error to record against
    /// it. A cancellation of the cycle itself propagates instead, so the unit is abandoned without recording. When
    /// <paramref name="unit"/> is given, the dispatch shares the relay's scope and runs as a step of that unit; a message
    /// dispatched in a scope of its own passes <see langword="null"/>. A step that ended the unit's transaction throws
    /// with the error to record, because the unit cannot record it.
    /// </summary>
    private async Task<string?> DispatchAsync(IServiceProvider services, OutboxMessageData message, IOutboxRelayUnit? unit, CancellationToken cancellationToken)
    {
        Activity? activity = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(message.TraceParent))
            {
                activity = StartPublishingActivity(message);
            }

            var dispatcher = ResolveDispatcher(services, message.Destination);
            if (unit is null)
            {
                await dispatcher.DispatchAsync(message, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await unit.RunStepAsync(token => dispatcher.DispatchAsync(message, token), cancellationToken).ConfigureAwait(false);
            }

            OutboxTelemetry.Relayed.Add(1);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Failed to publish outbox message {MessageId}", message.Id);
            OutboxTelemetry.Failed.Add(1);
            var error = exception.ToString();
            if (unit is not null && exception is OutboxTransactionEndedException transactionEnded)
            {
                transactionEnded.Failure = new OutboxMessageFailure(message.Id, error);
                throw;
            }

            return error;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>
    /// Starts the relay span of a message, parented on the trace that captured it. A stored trace parent that is not a
    /// W3C trace context — an old hierarchical activity ID, or a value that other code wrote — starts a new trace
    /// instead, so trace data never fails a delivery.
    /// </summary>
    private Activity? StartPublishingActivity(OutboxMessageData message)
    {
        if (ActivityContext.TryParse(message.TraceParent, message.TraceState, out var parent))
        {
            return OutboxTelemetry.ActivitySource.StartActivity("OutboxPublishing", ActivityKind.Producer, parent);
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("The trace parent of outbox message {MessageId} is not a W3C trace context; its relay span starts a new trace", message.Id);
        }

        return OutboxTelemetry.ActivitySource.StartActivity("OutboxPublishing", ActivityKind.Producer);
    }

    private static IOutboxDispatcher ResolveDispatcher(IServiceProvider services, OutboxDestination destination) =>
        services.GetServices<IOutboxDispatcher>().FirstOrDefault(dispatcher => dispatcher.Handles(destination))
            ?? throw new InvalidOperationException($"No {nameof(IOutboxDispatcher)} is registered for outbox destination '{destination}'.");
}

/// <summary>
/// The outcome of one relay cycle.
/// </summary>
/// <param name="Claimed">The number of messages the cycle claimed.</param>
/// <param name="Relayed">The number of claimed messages that were delivered.</param>
/// <param name="DeadLettered">The number of claimed messages that the store dead-lettered.</param>
internal readonly record struct OutboxRelayCycleResult(int Claimed, int Relayed, int DeadLettered = 0);
