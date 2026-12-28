using Vulthil.IntegrationTests.Fixtures;
using Vulthil.Messaging;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Runs the re-create of a changed queue against a real broker while a message waits for its delivery time. Such a
/// message cannot be moved out of a queue, so the bus must not delete the queue that holds it.
/// </summary>
public sealed class RabbitMqRecreateQueueWithDelayedMessagesIntegrationTests(IntegrationTestContainerHost containerHost) : RecreateChangedQueueTestCase(containerHost)
{
    private static readonly TimeSpan StatisticsLag = TimeSpan.FromSeconds(6);

    private static void ConsumeFromASingleActiveConsumerQueue(IMessagingConfigurator messaging) =>
        messaging.ConfigureQueue(QueueName, queue => queue
            .ConfigureQueue(definition => definition.SingleActiveConsumer = true)
            .AddConsumer<ProbeConsumer>());

    [Fact]
    public async Task AQueueThatHoldsAMessageForLaterIsRecreatedOnlyAfterTheMessageIsDelivered()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        Assert.SkipUnless(broker.HoldsMessagesForLater, "The broker does not hold a message until its delivery time.");
        await StartAndStopReplicaAsync(broker, ConsumeFromAQuorumQueue);
        await broker.SendProbesAsync(string.Empty, QueueName, [1], CancellationToken, DateTimeOffset.UtcNow.AddSeconds(35));
        await Task.Delay(StatisticsLag, CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromASingleActiveConsumerQueue, received, recreateChangedQueues: true);
        await Task.Delay(SeveralChecks + StatisticsLag, CancellationToken);
        var recreatedWithTheMessage = await broker.HasSingleActiveConsumerAsync(CancellationToken);
        var deliveredTooEarly = received.CountOf(1) > 0;
        var delivered = await received.WaitForAsync([1], Patience, CancellationToken);

        // Assert
        recreatedWithTheMessage.ShouldBeFalse();
        deliveredTooEarly.ShouldBeFalse();
        delivered.ShouldBeTrue("The message was lost.");
        (await broker.WaitForSingleActiveConsumerAsync(Patience, CancellationToken)).ShouldBeTrue("The queue was not re-created after the delivery.");
    }

    [Fact]
    public async Task AMessageForLaterThatIsPublishedDuringTheDrainIsDeliveredFromTheHoldingQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        Assert.SkipUnless(broker.HoldsMessagesForLater, "The broker does not hold a message until its delivery time.");
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);
        (await broker.WaitForQueueAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The drain did not start.");

        // Act
        await broker.SendProbesAsync(QueueName, string.Empty, [2], CancellationToken, DateTimeOffset.UtcNow.AddSeconds(20));
        received.Gate.SetResult();
        var recreated = await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken);
        var routeSwapped = await broker.WaitForTheRouteIntoTheHoldingQueueToGoAsync(Patience, CancellationToken);
        await replica.PublishAsync([3], CancellationToken);

        // Assert
        recreated.ShouldBeTrue("The queue was not re-created.");
        routeSwapped.ShouldBeTrue("The holding queue still gets new messages.");
        (await received.WaitForAsync([1, 2, 3], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
        received.CountOf(3).ShouldBe(1);
    }
}
