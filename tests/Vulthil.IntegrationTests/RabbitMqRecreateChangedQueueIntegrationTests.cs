using RabbitMQ.Client;
using Vulthil.IntegrationTests.Fixtures;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Runs the re-create of a changed queue against a real broker: a queue or a queue exchange that exists with other
/// settings is consumed as it is, then re-created once every consumer runs the new settings and the queue is idle, and
/// no message is lost on the way.
/// </summary>
public sealed class RabbitMqRecreateChangedQueueIntegrationTests(IntegrationTestContainerHost containerHost) : RecreateChangedQueueTestCase(containerHost)
{
    private const int QueueSettingsRefusedEventId = 1514;
    private const int QueueDrainStartedEventId = 1520;

    [Fact]
    public async Task AClassicQueueIsRecreatedAsAQuorumQueueAndKeepsEveryMessage()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        await broker.SendProbesAsync(string.Empty, QueueName, [1, 2, 3], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        var recreated = await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken);
        await replica.PublishAsync([4, 5], CancellationToken);

        // Assert
        recreated.ShouldBeTrue("The queue was not re-created as a quorum queue.");
        (await received.WaitForAsync([1, 2, 3, 4, 5], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task TheQueueIsNotRecreatedWhileAnOldVersionConsumesIt()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await using var oldVersion = await StartReplicaAsync(broker, ConsumeFromAClassicQueue, new ReceivedProbes(), recreateChangedQueues: false);
        await using var newVersion = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, new ReceivedProbes(), recreateChangedQueues: true);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var typeWhileBothRun = await broker.GetQueueTypeAsync(CancellationToken);
        await oldVersion.DisposeAsync();

        // Assert
        typeWhileBothRun.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken))
            .ShouldBeTrue("The queue was not re-created after the old version stopped.");
    }

    [Fact]
    public async Task AQueueAndAnExchangeThatAnotherLibraryMadeAreRecreated()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await broker.DeclareForeignTopologyAsync(CancellationToken);
        await broker.SendProbesAsync(string.Empty, QueueName, [1, 2], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        var queueRecreated = await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken);
        await replica.PublishAsync([3, 4], CancellationToken);

        // Assert
        queueRecreated.ShouldBeTrue("The queue was not re-created as a quorum queue.");
        (await broker.GetExchangeTypeAsync(CancellationToken)).ShouldBe(ExchangeType.Fanout);
        (await received.WaitForAsync([1, 2, 3, 4], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
    }

    [Fact]
    public async Task AHoldingQueueThatAStoppedRunLeftIsEmptiedIntoTheQueue()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAQuorumQueue);
        await broker.DeclareHoldingQueueAsync(CancellationToken);
        await broker.SendProbesAsync(string.Empty, HoldingQueueName, [1, 2], CancellationToken);
        var received = new ReceivedProbes();

        // Act
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);

        // Assert
        (await received.WaitForAsync([1, 2], Patience, CancellationToken)).ShouldBeTrue("The held messages did not arrive.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task TheQueueIsNotRecreatedWhileAConsumerHandlesAMessage()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var typeWhileHandling = await broker.GetQueueTypeAsync(CancellationToken);
        received.Gate.SetResult();

        // Assert
        typeWhileHandling.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken))
            .ShouldBeTrue("The queue was not re-created after the consumer handled the message.");
        (await received.WaitForAsync([1], Patience, CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task ABusyQueueIsDrainedAndRecreatedAndKeepsTheMessagesPublishedDuringTheDrain()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);
        (await broker.WaitForQueueAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The drain did not start.");

        // Act
        await replica.PublishAsync([2, 3], CancellationToken);
        received.Gate.SetResult();

        // Assert
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken)).ShouldBeTrue("The busy queue was not re-created.");
        (await received.WaitForAsync([1, 2, 3], Patience, CancellationToken)).ShouldBeTrue("Not every message arrived.");
        (await broker.WaitForQueueToGoAsync(HoldingQueueName, Patience, CancellationToken)).ShouldBeTrue("The holding queue was not deleted.");
    }

    [Fact]
    public async Task ABusyQueueIsNotDrainedWhileABackoffOnTheBrokerRunsButIsRecreatedOnceIdle()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        await broker.DeclareDrainBackoffAsync(DateTimeOffset.UtcNow.AddHours(1), CancellationToken);
        var received = new ReceivedProbes { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var logs = new CapturedLogs();
        await using var replica = await StartReplicaAsync(broker, ConsumeFromAQuorumQueue, received, recreateChangedQueues: true, logs);
        await replica.PublishAsync([1], CancellationToken);
        await received.Handling.Task.WaitAsync(Patience, CancellationToken);

        // Act
        await Task.Delay(SeveralChecks, CancellationToken);
        var drainedDuringTheBackoff = logs.Contains(QueueDrainStartedEventId);
        var typeDuringTheBackoff = await broker.GetQueueTypeAsync(CancellationToken);
        received.Gate.SetResult();

        // Assert
        drainedDuringTheBackoff.ShouldBeFalse("The bus drained the queue during the back-off.");
        typeDuringTheBackoff.ShouldNotBe("quorum");
        (await broker.WaitForQueueTypeAsync("quorum", Patience, CancellationToken)).ShouldBeTrue("The queue was not re-created once it was idle.");
        (await broker.WaitForQueueToGoAsync(BackoffQueueName, Patience, CancellationToken)).ShouldBeTrue("The back-off was not deleted after the re-create.");
        (await received.WaitForAsync([1], Patience, CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task AChangedQueueIsExplainedWithTheBrokersReasonWhenTheBusDoesNotRecreateIt()
    {
        // Arrange
        await using var broker = await StartBrokerAsync();
        await StartAndStopReplicaAsync(broker, ConsumeFromAClassicQueue);
        using var logs = new CapturedLogs();

        // Act
        using var host = await StartHostAsync(broker, ConsumeFromAQuorumQueue, new ReceivedProbes(), recreateChangedQueues: false, logs);
        var explained = await logs.WaitForAsync(QueueSettingsRefusedEventId, Patience, CancellationToken);
        await host.StopAsync(CancellationToken);

        // Assert
        explained.ShouldNotBeNull("The refused queue was not explained.");
        explained.ShouldContain($"queue '{QueueName}'");
        explained.ShouldContain("PRECONDITION_FAILED");
        explained.ShouldContain("RecreateChangedQueues");
    }
}
