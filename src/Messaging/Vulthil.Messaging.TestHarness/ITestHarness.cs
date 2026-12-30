using Vulthil.Messaging.Abstractions.Consumers;

namespace Vulthil.Messaging.TestHarness;

/// <summary>
/// In-memory messaging test harness. Captures every message produced and consumed through the in-memory
/// transport so tests can assert on messaging behaviour with no broker, and lets a test stand in for an
/// external service by handling published messages or responding to requests.
/// </summary>
/// <remarks>
/// <para>The harness dispatches synchronously: by the time a publish, send, or request call completes, every
/// consumer (and registered <see cref="Handle{TMessage}"/>/<see cref="Respond{TRequest, TResponse}"/> stub)
/// it triggered has run, so assertions need no polling.</para>
/// <para>A message with a delivery time (<c>IPublishContext.SetDeliveryTime</c>) is captured at once, but it runs its
/// consumers and stubs only when the registered <see cref="TimeProvider"/> reaches that time, in every queue: the
/// harness does not check that the queue is a quorum queue, which the broker needs. Register a fake clock to move the
/// time in a test, and call <see cref="WaitForDueMessagesAsync"/> before the assertions. While the host is stopped or
/// paused, the messages wait, and the ones that became due are delivered when it starts again.</para>
/// <para>Messages are routed as the broker routes them. A publish reaches every queue with a subscription that matches
/// the exchange type and the routing key of the message, and each queue gets its own copy, with its own retry rounds.
/// The stubs run with any routing key. A send reaches only the queue that its address names: the name of a
/// <c>queue:</c> address, or the path of an <c>amqp:</c>, <c>amqps:</c>, or <c>rabbitmq:</c> address, matched
/// case-sensitively. A send to a queue that the application does not configure runs none of its consumers, because on a
/// broker that queue can belong to another service. <see cref="Sent{TMessage}"/> still captures it, with its
/// <see cref="CapturedMessage{TMessage}.DestinationAddress"/>, and the <see cref="Handle{TMessage}"/> stubs still run.
/// A request is routed as a publish, and a request consumer also runs for a message that is published or sent, but then
/// nobody gets its reply.</para>
/// <para>A queue rejects a message that is sent to it when none of its consumers handles the type of the message, as on the
/// broker. The send completes and a warning is logged with the event id of the RabbitMQ transport (1101). A
/// <see cref="Handle{TMessage}"/> stub still runs, but it does not change what the queue does.</para>
/// <para>Consumers run with the same delivery rules as the broker transport. A one-way consumer that throws is
/// retried per its configured policy, in rounds: each round runs only the consumers that failed in the round before,
/// and the retries run back-to-back with no back-off. Once a consumer has failed for good, a <c>Fault&lt;T&gt;</c> is
/// captured in <see cref="Published{TMessage}"/> and runs any <see cref="Handle{TMessage}"/> stub for it — the publish
/// or send itself still completes, and throws only what such a stub throws. Like the broker, the harness never delivers
/// the fault to a registered <c>IConsumer&lt;Fault&lt;T&gt;&gt;</c>. A request consumer's exception is surfaced as a
/// failed request result.</para>
/// <para>A queue that cannot read the JSON of a message as its message type, or its partition key, runs no consumer, no
/// retry and no fault, as on the broker, and the other queues and the stubs still get the message. The outermost call
/// throws the exception after that, by the same rules as for a <see cref="Handle{TMessage}"/> stub that throws. Nobody
/// answers a request that cannot be read, so a consumer that makes one gets a timeout failure.</para>
/// <para>A message that a consumer failed for good, or that its queue rejected, is kept when that queue has a dead-letter
/// queue. The application's <see cref="IDeadLetterReplayer"/> delivers it to that queue again, as on the
/// broker: every consumer of the queue runs. The consumers have run when the replay call completes.</para>
/// <para>The harness is a singleton per host. It is also registered as a
/// <see cref="Vulthil.Extensions.Testing.IResettableTestState"/>, so <c>Vulthil.xUnit</c> clears its captured messages,
/// its dead-lettered messages and its stubs after each test, and drops the messages that still wait for their delivery
/// time. <see cref="Clear"/> clears only the captured messages.</para>
/// </remarks>
public interface ITestHarness
{
    /// <summary>Gets the messages published via <c>IPublisher.PublishAsync</c> that are assignable to <typeparamref name="TMessage"/>, in order.</summary>
    /// <typeparam name="TMessage">The message type to filter by.</typeparam>
    IReadOnlyList<CapturedMessage<TMessage>> Published<TMessage>() where TMessage : notnull;

    /// <summary>
    /// Gets the messages sent via <c>ISendEndpoint.SendAsync</c> that are assignable to <typeparamref name="TMessage"/>,
    /// in order. The <see cref="CapturedMessage{TMessage}.DestinationAddress"/> of each one is the address it was sent to.
    /// </summary>
    /// <typeparam name="TMessage">The message type to filter by.</typeparam>
    IReadOnlyList<CapturedMessage<TMessage>> Sent<TMessage>() where TMessage : notnull;

    /// <summary>Gets the messages delivered to a registered consumer that are assignable to <typeparamref name="TMessage"/>, in order. A message handled by several consumers is captured once per consumer.</summary>
    /// <typeparam name="TMessage">The message type to filter by.</typeparam>
    IReadOnlyList<CapturedMessage<TMessage>> Consumed<TMessage>() where TMessage : notnull;

    /// <summary>Gets the requests issued via <c>IRequester.RequestAsync</c> that are assignable to <typeparamref name="TMessage"/>, in order.</summary>
    /// <typeparam name="TMessage">The request type to filter by.</typeparam>
    IReadOnlyList<CapturedMessage<TMessage>> Requested<TMessage>() where TMessage : notnull;

    /// <summary>
    /// Registers a stub that runs whenever a <typeparamref name="TMessage"/> is published or sent (to any address), in
    /// addition to any registered consumers. Use it to stand in for a downstream service — the stub can publish or send
    /// follow-up messages through its context.
    /// </summary>
    /// <typeparam name="TMessage">The message type to react to.</typeparam>
    /// <param name="handler">The stub invoked with the delivered message context.</param>
    /// <remarks>
    /// A stub that throws, for example from an assertion, does not stop the delivery: every consumer and every other stub
    /// still runs, and a message that failed for good is still kept for a replay. The publish, send, or replay call that
    /// ran the stub throws the exception after that, and <see cref="WaitForDueMessagesAsync"/> throws it for a message with
    /// a delivery time. A single exception is thrown itself, and several come in one <see cref="AggregateException"/>, in the
    /// order in which the stubs threw them. When the token of the call ends the delivery, the call throws an
    /// <see cref="OperationCanceledException"/>, and what the stubs threw before that is its inner exception.
    /// <para>
    /// When a consumer or another stub makes the call, that call completes as on a broker, and the outermost call throws the
    /// exception: the one that the test made, or <see cref="WaitForDueMessagesAsync"/>. A request also throws what the stubs
    /// threw for the messages that its request consumer or its <see cref="Respond{TRequest, TResponse}"/> stub published,
    /// after the reply is complete. A call that nobody waited for, and that is still running when the outermost call is
    /// complete, throws the later exceptions itself.
    /// </para>
    /// </remarks>
    void Handle<TMessage>(Func<IMessageContext<TMessage>, Task> handler) where TMessage : notnull;

    /// <summary>
    /// Registers a stub that answers requests of type <typeparamref name="TRequest"/> with a
    /// <typeparamref name="TResponse"/>, standing in for an external request consumer. A registered responder
    /// takes precedence over a real request consumer for the same request type.
    /// </summary>
    /// <typeparam name="TRequest">The request type to answer.</typeparam>
    /// <typeparam name="TResponse">The response type to return.</typeparam>
    /// <param name="responder">The stub invoked with the request context to produce the response.</param>
    void Respond<TRequest, TResponse>(Func<IMessageContext<TRequest>, TResponse> responder)
        where TRequest : notnull
        where TResponse : notnull;

    /// <summary>
    /// Waits until every message whose delivery time has come has run its consumers and stubs. Call it after the test
    /// moves the clock and before it asserts, because a delivery that the clock starts can still run when the clock call
    /// returns. A message whose delivery time is still in the future does not hold up the call.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait; the deliveries go on.</param>
    /// <returns>A task that completes when no due message is left to deliver.</returns>
    /// <remarks>
    /// The publish of such a message is complete long before its delivery, so the call also throws what the publish
    /// would throw without a delivery time, such as the exception of a <see cref="Handle{TMessage}"/> stub. Several
    /// failures come in one <see cref="AggregateException"/>.
    /// </remarks>
    /// <exception cref="NotSupportedException">This implementation of the harness does not define this member.</exception>
    Task WaitForDueMessagesAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"The test harness '{GetType().FullName}' does not support messages with a delivery time.");

    /// <summary>
    /// Clears all captured published, sent, consumed, and requested messages. Registered stubs are retained, and so are the
    /// messages that wait for their delivery time and the dead-lettered messages that an <see cref="IDeadLetterReplayer"/>
    /// can deliver again.
    /// </summary>
    void Clear();
}
