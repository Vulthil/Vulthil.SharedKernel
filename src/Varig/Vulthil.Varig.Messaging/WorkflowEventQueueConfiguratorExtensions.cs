using Varig;
using Vulthil.Messaging.Queues;

namespace Vulthil.Varig.Messaging;

/// <summary>Gives the events that a queue receives to the workflows that wait for them.</summary>
public static class WorkflowEventQueueConfiguratorExtensions
{
    /// <summary>
    /// Adds a consumer that gives each <typeparamref name="TEvent"/> of the queue to the workflows that wait for it, with
    /// <see cref="IWorkflowClient.ReceiveEventAsync{TEvent}"/>.
    /// </summary>
    /// <typeparam name="TEvent">The event type. Varig needs it registered with <c>AddEvent</c> and a correlation key selector.</typeparam>
    /// <param name="queue">The queue that receives the event.</param>
    /// <param name="configureRetry">
    /// Sets how often a store failure is tried again before the delivery fails. Without it, the consumer tries again 10
    /// times, after 1 second, doubling up to 5 minutes.
    /// </param>
    /// <returns>The queue configurator, to chain registrations.</returns>
    /// <remarks>
    /// <para>
    /// The event id comes from the event name and the message id, so the store drops a redelivered message. A malformed
    /// event (a <see langword="null"/> correlation key, or a selector that throws) fails at once with an
    /// <see cref="ArgumentException"/>, which is never tried again. A failed delivery publishes a fault and goes to the
    /// queue's dead-letter queue (<c>UseDeadLetterQueue</c>); without one, the broker drops it.
    /// </para>
    /// <para>
    /// The consumer has a retry policy of its own, so the queue's <c>UseRetry</c> does not apply to it.
    /// </para>
    /// <para>
    /// An event that is registered with Varig's <c>StartOnEvent</c> also starts its workflow, when no run has the id yet.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is <see langword="null"/>.</exception>
    public static IQueueConfigurator AddWorkflowEvent<TEvent>(this IQueueConfigurator queue, Action<RetryPolicyConfigurator>? configureRetry = null)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(queue);
        return queue.AddConsumer<WorkflowEventConsumer<TEvent>>(consumer => consumer.UseRetry(retry =>
        {
            if (configureRetry is null)
            {
                retry.Exponential(10, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
            }
            else
            {
                configureRetry(retry);
            }

            retry.Ignore<ArgumentException>();
        }));
    }
}
