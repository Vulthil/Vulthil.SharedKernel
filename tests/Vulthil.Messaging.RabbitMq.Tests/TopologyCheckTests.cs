using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.RabbitMq.Consumers;
using Vulthil.Messaging.RabbitMq.Management;
using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class TopologyCheckTests : BaseUnitTestCase
{
    private const string Queue = "orders";
    private const string QueuePath = "/api/queues/shop/orders";
    private const string StaleDeletePath = "/api/bindings/shop/e/OrderCancelled/e/orders/~";
    private const string HoldingQueuePath = "/api/queues/shop/orders.Recreate";
    private const string HoldingQueue = "orders.Recreate";
    private const string EmptyHoldingQueueJson = """{"name":"orders.Recreate","messages":0}""";
    private const string LockQueue = "orders.Recreate.Lock";
    private const string BackoffQueue = "orders.Recreate.Backoff";
    private const string BackoffQueuePath = "/api/queues/shop/orders.Recreate.Backoff";
    private const ushort ResourceLocked = 405;
    private const ushort PreconditionFailed = 406;
    private const int TopologyCheckFailedEventId = 1502;
    private const int ConsumerDetailsUnavailableEventId = 1503;
    private const int QueueDrainStartedEventId = 1520;
    private const int QueueDrainTimedOutEventId = 1521;
    private const int HoldingQueueKeptEventId = 1522;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StatisticsLag = TimeSpan.FromSeconds(6);

    private readonly FakeManagementApi _api = new();
    private readonly TimerAwareFakeTimeProvider _timeProvider = new();
    private readonly CapturingLogger _logger = new();
    private readonly RabbitMqManagementClient _managementClient;
    private readonly ConsumedQueue _queue;
    private readonly string _ownTag;
    private readonly Lazy<TopologyCheck> _lazyTarget;
    private TopologyCheckSettings _settings = new(Interval, RemoveStaleBindings: true, RecreateChangedQueues: false);
    private TopologyCheck Target => _lazyTarget.Value;

    public TopologyCheckTests()
    {
        var provider = TestProviders.Build(messaging => messaging.ConfigureQueue(Queue, queue => queue.AddConsumer<OrderPlacedConsumer>()));
        var definition = provider.QueueDefinitions.Single();
        var topology = RabbitMqQueueTopology.Create(definition, provider, new QueueDispatchPlans(provider, definition));
        _ownTag = RabbitMqConsumerTag.Create(topology.Fingerprint);
        _queue = new ConsumedQueue(topology, new HashSet<string> { _ownTag });

        var factory = new ConnectionFactory { HostName = "broker.local", VirtualHost = "shop" };
        _managementClient = new RabbitMqManagementClient(RabbitMqManagementEndpoint.Create(null, factory), _api);

        GetMock<IConnection>()
            .Setup(connection => connection.CreateChannelAsync(It.IsAny<CreateChannelOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GetMock<IChannel>().Object);
        UseLiveConsumerCount(1);
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclarePassiveAsync(HoldingQueue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueDeclareOk(HoldingQueue, 0, 0));

        _lazyTarget = new(CreateTopologyCheck);
    }

    private TopologyCheck CreateTopologyCheck() =>
        new([_queue], GetMock<IConnection>().Object, _managementClient, _settings, _timeProvider, _logger);

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_lazyTarget.IsValueCreated)
        {
            await Target.DisposeAsync();
        }

        _managementClient.Dispose();
        _api.Dispose();
        await base.DisposeAsyncCore();
    }

    private static string ConsumersJson(params string[] tags) =>
        JsonSerializer.Serialize(new { consumer_details = tags.Select(tag => new { consumer_tag = tag }) });

    private void UseLiveConsumerCount(uint consumerCount) =>
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclarePassiveAsync(Queue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueDeclareOk(Queue, 0, consumerCount));

    private void RespondWithBindings()
    {
        var placed = typeof(OrderPlaced).FullName!;
        _api
            .Respond(HttpMethod.Get, $"{QueuePath}/bindings", $$"""
                [{"source":"","destination":"orders","destination_type":"queue","routing_key":"orders","arguments":{},"properties_key":"orders"},
                 {"source":"orders","destination":"orders","destination_type":"queue","routing_key":"","arguments":{},"properties_key":"~"}]
                """)
            .Respond(HttpMethod.Get, "/api/exchanges/shop/orders/bindings/destination", $$"""
                [{"source":"{{placed}}","destination":"orders","destination_type":"exchange","routing_key":"","arguments":{},"properties_key":"~"},
                 {"source":"OrderCancelled","destination":"orders","destination_type":"exchange","routing_key":"","arguments":{},"properties_key":"~"}]
                """)
            .Respond(HttpMethod.Delete, StaleDeletePath, string.Empty, HttpStatusCode.NoContent);
    }

    private int LoggedCount(int eventId) => _logger.Entries.Count(entry => entry.Id == eventId);

    private static string QueueJson(int messages, params string[] tags) =>
        JsonSerializer.Serialize(new { consumer_details = tags.Select(tag => new { consumer_tag = tag }), messages });

    private static string DelayedQueueJson(int messagesDelayed, params string[] tags) =>
        JsonSerializer.Serialize(new { consumer_details = tags.Select(tag => new { consumer_tag = tag }), messages = messagesDelayed, messages_delayed = messagesDelayed });

    private void UseAChangedQueue()
    {
        _settings = _settings with { RemoveStaleBindings = false, RecreateChangedQueues = true };
        _queue.Topology.Drift.MarkQueue();
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(HoldingQueue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _api.Replace(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson))
            .ReturnsAsync(new QueueDeclareOk(HoldingQueue, 0, 0));
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeleteAsync(HoldingQueue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _api.Replace(HttpMethod.Get, HoldingQueuePath, string.Empty, HttpStatusCode.NotFound))
            .ReturnsAsync(0u);
        var deleted = false;
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(() => deleted ? Task.FromResult(new QueueDeclareOk(Queue, 0, 0)) : Task.FromException<QueueDeclareOk>(Refusal(PreconditionFailed)));
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeleteAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => deleted = true)
            .ReturnsAsync(0u);
    }

    private async Task<int> CompleteWithStatisticsWaitsAsync(Task check, int nextTimer = 1)
    {
        while (await Task.WhenAny(_timeProvider.WaitForTimerAsync(nextTimer), check).WaitAsync(Patience, CancellationToken) != check)
        {
            _timeProvider.Advance(StatisticsLag);
            nextTimer++;
        }

        await check;
        return nextTimer;
    }

    private static OperationInterruptedException Refusal(ushort replyCode) =>
        new(new ShutdownEventArgs(ShutdownInitiator.Peer, replyCode, "refused"));

    private static Task<T> RefuseUntilDeletedThenDeclareUnlessStopped<T>(bool deleted, Action declaredAgain, T result, CancellationToken token)
    {
        if (!deleted)
        {
            return Task.FromException<T>(Refusal(PreconditionFailed));
        }

        if (token.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(token);
        }

        declaredAgain();
        return Task.FromResult(result);
    }

    private void VerifyQueueDeleted(string queue, Times times) =>
        GetMock<IChannel>().Verify(
            channel => channel.QueueDeleteAsync(queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            times);

    private void VerifyHoldingQueueDeclared(Times times) =>
        GetMock<IChannel>().Verify(
            channel => channel.QueueDeclareAsync(HoldingQueue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            times);

    private void VerifyRoutedToTheQueueAgain()
    {
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        GetMock<IChannel>().Verify(
            channel => channel.QueueUnbindAsync(HoldingQueue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void RespondWithBackoff(DrainBackoff backoff) =>
        _api.Respond(HttpMethod.Get, BackoffQueuePath, JsonSerializer.Serialize(new { name = BackoffQueue, arguments = backoff.ToArguments() }));

    private List<string> HoldMessages(int count, TimeSpan timePerMove = default, BasicProperties? properties = null)
    {
        var steps = new List<string>();
        var held = (uint)count;
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclarePassiveAsync(HoldingQueue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new QueueDeclareOk(HoldingQueue, held, 0));
        GetMock<IChannel>()
            .Setup(channel => channel.BasicGetAsync(HoldingQueue, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (held == 0)
                {
                    return null;
                }

                held--;
                steps.Add("moved");
                _timeProvider.Advance(timePerMove);
                return new BasicGetResult(held + 1, false, Queue, string.Empty, held, properties ?? new BasicProperties(), ReadOnlyMemory<byte>.Empty);
            });
        GetMock<IChannel>()
            .Setup(channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("routed"))
            .Returns(Task.CompletedTask);
        return steps;
    }

    private List<IDictionary<string, object?>> ListDeclaredBackoffs()
    {
        var declared = new List<IDictionary<string, object?>>();
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(BackoffQueue, true, false, false, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string _, bool _, bool _, bool _, IDictionary<string, object?> arguments, bool _, bool _, CancellationToken _) =>
            {
                declared.Add(arguments);
                _api.Respond(HttpMethod.Get, BackoffQueuePath, JsonSerializer.Serialize(new { name = BackoffQueue, arguments }));
            })
            .ReturnsAsync(new QueueDeclareOk(BackoffQueue, 0, 0));
        return declared;
    }

    [Fact]
    public async Task CheckRemovesOnlyTheUndeclaredBindingWhenEveryConsumerAgrees()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag, RabbitMqConsumerTag.Create(_queue.Topology.Fingerprint)));
        UseLiveConsumerCount(2);
        RespondWithBindings();

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Requests.Where(request => request.Method == HttpMethod.Delete).ShouldHaveSingleItem().Path.ShouldBe(StaleDeletePath);
    }

    [Fact]
    public async Task CheckRemovesNothingWhileTheApiDoesNotListEveryLiveConsumerYet()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        UseLiveConsumerCount(2);
        RespondWithBindings();

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Requests.ShouldNotContain(request => request.Method == HttpMethod.Delete);
        _api.Count(HttpMethod.Get, $"{QueuePath}/bindings").ShouldBe(0);
    }

    [Fact]
    public async Task CheckRemovesNothingWhileAConsumerRunsAnotherTopology()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag, RabbitMqConsumerTag.Create("fedcba9876543210")));
        UseLiveConsumerCount(2);
        RespondWithBindings();

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Requests.ShouldNotContain(request => request.Method == HttpMethod.Delete);
        _api.Count(HttpMethod.Get, $"{QueuePath}/bindings").ShouldBe(0);
    }

    [Fact]
    public async Task CheckDeclaresTheQueueBindingsAgainEvenWhenConsumersDoNotAgree()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task MissingConsumerDetailsAreLoggedOnceAndRemoveNothing()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, """{"name":"orders"}""");
        RespondWithBindings();

        // Act
        await Target.CheckAsync(_queue, CancellationToken);
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        LoggedCount(ConsumerDetailsUnavailableEventId).ShouldBe(1);
        _api.Requests.ShouldNotContain(request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task CheckRemovesNoStaleBindingWhenOnlyTheRecreateIsOn()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false, RecreateChangedQueues = true };
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        RespondWithBindings();

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Count(HttpMethod.Get, $"{QueuePath}/bindings").ShouldBe(0);
        _api.Requests.ShouldNotContain(request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task CheckFinishesALeftHoldingQueueWhenTheRecreateIsOff()
    {
        // Arrange
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        RespondWithBindings();

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        VerifyQueueDeleted(HoldingQueue, Times.Once());
        VerifyQueueDeleted(Queue, Times.Never());
    }

    [Fact]
    public async Task AfterARecreateTheHeldMessagesMoveIntoTheQueueBeforeNewMessagesAreRoutedToItAgain()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));
        var steps = HoldMessages(2);

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        steps.ShouldBe(["routed", "moved", "moved", "routed"]);
        VerifyQueueDeleted(Queue, Times.Once());
        VerifyQueueDeleted(HoldingQueue, Times.Once());
    }

    [Fact]
    public async Task AFinishRoutesNewMessagesToTheQueueBeforeItMovesTheHeldMessagesBecauseTheQueueKeptItsRoute()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        var steps = HoldMessages(2);

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        steps.ShouldBe(["routed", "moved", "moved"]);
        VerifyQueueDeleted(HoldingQueue, Times.Once());
    }

    [Fact]
    public async Task AHeldMessageMovesWithoutItsUserIdBecauseTheBrokerRefusesTheUserIdOfAnotherPublisher()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        HoldMessages(1, properties: new BasicProperties { MessageId = "message-1", UserId = "publisher" });

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        GetMock<IChannel>().Verify(
            channel => channel.BasicPublishAsync(
                string.Empty,
                Queue,
                true,
                It.Is<BasicProperties>(properties => properties.MessageId == "message-1" && !properties.IsUserIdPresent()),
                It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TheMoveBeforeTheRouteSwapStopsAfterTenSecondsAndTheRestMovesAfterTheSwap()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));
        var steps = HoldMessages(15, timePerMove: TimeSpan.FromSeconds(1));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        steps.ShouldBe(["routed", .. Enumerable.Repeat("moved", 10), "routed", .. Enumerable.Repeat("moved", 5)]);
        VerifyQueueDeleted(HoldingQueue, Times.Once());
    }

    [Fact]
    public async Task AStopWhileTheHeldMessagesMoveBeforeTheRouteSwapRoutesNewMessagesToTheQueueAgain()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));
        var steps = HoldMessages(2);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        GetMock<IChannel>()
            .Setup(channel => channel.BasicGetAsync(HoldingQueue, false, It.IsAny<CancellationToken>()))
            .Callback(() => stop.Cancel())
            .ThrowsAsync(new OperationCanceledException());

        // Act
        var check = CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, stop.Token));

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => check);
        steps.ShouldBe(["routed", "routed"]);
        GetMock<IChannel>().Verify(
            channel => channel.QueueUnbindAsync(HoldingQueue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyQueueDeleted(HoldingQueue, Times.Never());
    }

    [Fact]
    public async Task CheckFinishesALeftHoldingQueueButRecreatesNothingWhileConsumersDoNotAgree()
    {
        // Arrange
        _settings = _settings with { RecreateChangedQueues = true };
        _queue.Topology.Drift.MarkQueue();
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        VerifyQueueDeleted(HoldingQueue, Times.Once());
        VerifyQueueDeleted(Queue, Times.Never());
        _queue.Topology.Drift.QueueDiffers.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckDoesNotDeclareTheBindingsAgainWhileAnotherProcessRecreatesTheQueue()
    {
        // Arrange
        _settings = _settings with { RecreateChangedQueues = true };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(LockQueue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Refusal(ResourceLocked));

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyQueueDeleted(HoldingQueue, Times.Never());
    }

    [Fact]
    public async Task AStopAfterTheExchangeIsDeletedStillDeclaresTheExchangeAgain()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false, RecreateChangedQueues = true };
        _queue.Topology.Drift.MarkExchange();
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var deleted = false;
        var declaredAgain = false;
        GetMock<IChannel>()
            .Setup(channel => channel.ExchangeDeclareAsync(Queue, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, bool _, bool _, IDictionary<string, object?> _, bool _, bool _, CancellationToken token) =>
                RefuseUntilDeletedThenDeclareUnlessStopped(deleted, () => declaredAgain = true, true, token));
        GetMock<IChannel>()
            .Setup(channel => channel.ExchangeDeleteAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                deleted = true;
                stop.Cancel();
            })
            .Returns(Task.CompletedTask);

        // Act
        var check = Target.CheckAsync(_queue, stop.Token);

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => check.WaitAsync(Patience, CancellationToken));
        declaredAgain.ShouldBeTrue();
    }

    [Fact]
    public async Task AStopAfterTheQueueIsDeletedStillDeclaresTheQueueAgain()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false, RecreateChangedQueues = true };
        _queue.Topology.Drift.MarkQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var deleted = false;
        var declaredAgain = false;
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeclareAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string _, bool _, bool _, bool _, IDictionary<string, object?> _, bool _, bool _, CancellationToken token) =>
                RefuseUntilDeletedThenDeclareUnlessStopped(deleted, () => declaredAgain = true, new QueueDeclareOk(Queue, 0, 0), token));
        GetMock<IChannel>()
            .Setup(channel => channel.QueueDeleteAsync(Queue, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                deleted = true;
                stop.Cancel();
            })
            .ReturnsAsync(0u);

        // Act
        var check = Target.CheckAsync(_queue, stop.Token);
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);
        _timeProvider.Advance(StatisticsLag);

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => check.WaitAsync(Patience, CancellationToken));
        declaredAgain.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckDeclaresTheBindingsAgainWhenNoHoldingQueueExists()
    {
        // Arrange
        _settings = _settings with { RecreateChangedQueues = true };
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Count(HttpMethod.Get, HoldingQueuePath).ShouldBe(1);
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ABusyChangedQueueIsDrainedAndRecreatedOnceItIsIdle()
    {
        // Arrange
        UseAChangedQueue();
        _api
            .Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        VerifyQueueDeleted(Queue, Times.Once());
        VerifyQueueDeleted(HoldingQueue, Times.Once());
        LoggedCount(QueueDrainStartedEventId).ShouldBe(1);
        _queue.Topology.Drift.QueueDiffers.ShouldBeFalse();
    }

    [Fact]
    public async Task AChangedQueueThatHoldsAMessageForLaterIsNeitherDrainedNorDeletedBecauseADeleteWouldLoseTheMessage()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, DelayedQueueJson(1, _ownTag));

        // Act
        await Target.CheckAsync(_queue, CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        LoggedCount(QueueDrainStartedEventId).ShouldBe(0);
        VerifyQueueDeleted(Queue, Times.Never());
        VerifyHoldingQueueDeclared(Times.Never());
        _queue.Topology.Drift.QueueDiffers.ShouldBeTrue();
    }

    [Fact]
    public async Task AChangedQueueThatGetsAMessageForLaterDuringItsDrainIsNotDeleted()
    {
        // Arrange
        UseAChangedQueue();
        _api
            .Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, DelayedQueueJson(1, _ownTag));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        LoggedCount(QueueDrainTimedOutEventId).ShouldBe(1);
        VerifyQueueDeleted(Queue, Times.Never());
        _queue.Topology.Drift.QueueDiffers.ShouldBeTrue();
    }

    [Fact]
    public async Task ALeftHoldingQueueIsFinishedAlsoWhileTheChangedQueueHoldsAMessageForLater()
    {
        // Arrange
        UseAChangedQueue();
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, DelayedQueueJson(1, _ownTag));
        var steps = HoldMessages(2);

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        steps.ShouldBe(["routed", "moved", "moved"]);
        VerifyQueueDeleted(HoldingQueue, Times.Once());
        VerifyQueueDeleted(Queue, Times.Never());
        _queue.Topology.Drift.QueueDiffers.ShouldBeTrue();
    }

    [Fact]
    public async Task AHoldingQueueThatHoldsAMessageForLaterStaysUntilACheckFindsItEmpty()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, """{"name":"orders.Recreate","messages":1,"messages_delayed":1}""")
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));

        // Act
        var nextTimer = await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));
        var loggedWhileAMessageWaited = LoggedCount(HoldingQueueKeptEventId);
        VerifyQueueDeleted(HoldingQueue, Times.Never());
        _api.Replace(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson);
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken), nextTimer);

        // Assert
        loggedWhileAMessageWaited.ShouldBe(1);
        VerifyQueueDeleted(HoldingQueue, Times.Once());
    }

    [Fact]
    public async Task AFinishRoutesNothingIntoTheHoldingQueueSoNoMessageArrivesTwiceWhileTheHoldingQueueStays()
    {
        // Arrange
        _settings = _settings with { RemoveStaleBindings = false };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, EmptyHoldingQueueJson)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson(_ownTag));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(HoldingQueue, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        GetMock<IChannel>().Verify(
            channel => channel.QueueUnbindAsync(HoldingQueue, typeof(OrderPlaced).FullName!, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ADrainThatDoesNotEndInTimeKeepsAnotherProcessFromDrainingUntilTheBackoffOnTheBrokerEnds()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag));
        var backoffs = ListDeclaredBackoffs();
        var nextTimer = await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));
        await using var otherProcess = CreateTopologyCheck();

        // Act
        await otherProcess.CheckAsync(_queue, CancellationToken).WaitAsync(Patience, CancellationToken);
        var drainsDuringTheBackoff = LoggedCount(QueueDrainStartedEventId);
        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        await CompleteWithStatisticsWaitsAsync(otherProcess.CheckAsync(_queue, CancellationToken), nextTimer);

        // Assert
        drainsDuringTheBackoff.ShouldBe(1);
        LoggedCount(QueueDrainStartedEventId).ShouldBe(2);
        LoggedCount(QueueDrainTimedOutEventId).ShouldBe(2);
        backoffs.Select(arguments => (int)arguments["failed-drains"]!).ShouldBe([1, 2]);
        backoffs.Select(arguments => (long)arguments["x-expires"]!).ShouldBe([(long)TimeSpan.FromMinutes(65).TotalMilliseconds, (long)TimeSpan.FromMinutes(70).TotalMilliseconds]);
        VerifyQueueDeleted(BackoffQueue, Times.Once());
        VerifyQueueDeleted(Queue, Times.Never());
        _queue.Topology.Drift.QueueDiffers.ShouldBeTrue();
    }

    [Fact]
    public async Task AnIdleQueueIsRecreatedWithoutADrainDuringTheBackoffAndTheBackoffIsDeleted()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(0, _ownTag));
        RespondWithBackoff(DrainBackoff.After(previous: null, _timeProvider.GetUtcNow()));

        // Act
        await CompleteWithStatisticsWaitsAsync(Target.CheckAsync(_queue, CancellationToken));

        // Assert
        VerifyQueueDeleted(Queue, Times.Once());
        VerifyQueueDeleted(BackoffQueue, Times.Once());
        LoggedCount(QueueDrainStartedEventId).ShouldBe(0);
        _queue.Topology.Drift.QueueDiffers.ShouldBeFalse();
    }

    [Fact]
    public async Task ABusyQueueIsNotDrainedDuringTheBackoff()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag));
        RespondWithBackoff(DrainBackoff.After(previous: null, _timeProvider.GetUtcNow()));

        // Act
        await Target.CheckAsync(_queue, CancellationToken).WaitAsync(Patience, CancellationToken);

        // Assert
        LoggedCount(QueueDrainStartedEventId).ShouldBe(0);
        VerifyQueueDeleted(Queue, Times.Never());
        VerifyQueueDeleted(BackoffQueue, Times.Never());
        VerifyHoldingQueueDeclared(Times.Never());
    }

    [Fact]
    public async Task AStopDuringTheDrainRoutesNewMessagesToTheQueueAgain()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var check = Target.CheckAsync(_queue, stop.Token);
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);

        // Act
        await stop.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => check.WaitAsync(Patience, CancellationToken));
        VerifyRoutedToTheQueueAgain();
        VerifyQueueDeleted(Queue, Times.Never());
    }

    [Fact]
    public async Task AManagementApiErrorDuringTheDrainRoutesNewMessagesToTheQueueAgain()
    {
        // Arrange
        UseAChangedQueue();
        _api
            .Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag))
            .Respond(HttpMethod.Get, QueuePath, string.Empty, HttpStatusCode.InternalServerError);
        var check = Target.CheckAsync(_queue, CancellationToken);
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);

        // Act
        _timeProvider.Advance(StatisticsLag);

        // Assert
        await Should.ThrowAsync<HttpRequestException>(() => check.WaitAsync(Patience, CancellationToken));
        VerifyRoutedToTheQueueAgain();
        VerifyQueueDeleted(Queue, Times.Never());
    }

    [Fact]
    public async Task AStopDuringTheUnbindRoutesNewMessagesToTheQueueAgain()
    {
        // Arrange
        UseAChangedQueue();
        _api.Respond(HttpMethod.Get, QueuePath, QueueJson(2, _ownTag));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        GetMock<IChannel>()
            .Setup(channel => channel.QueueUnbindAsync(Queue, Queue, string.Empty, It.IsAny<IDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Callback(() => stop.Cancel())
            .ThrowsAsync(new OperationCanceledException());

        // Act
        var check = Target.CheckAsync(_queue, stop.Token);

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => check.WaitAsync(Patience, CancellationToken));
        VerifyRoutedToTheQueueAgain();
        VerifyQueueDeleted(Queue, Times.Never());
    }

    [Fact]
    public async Task TheFirstCheckRunsOneIntervalAfterStart()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));
        Target.Start();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);

        // Act
        _timeProvider.Advance(Interval - TimeSpan.FromSeconds(1));

        // Assert
        _api.Count(HttpMethod.Get, QueuePath).ShouldBe(0);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await _timeProvider.WaitForTimerAsync(2).WaitAsync(Patience, CancellationToken);
        _api.Count(HttpMethod.Get, QueuePath).ShouldBe(1);
    }

    [Fact]
    public async Task AFailedCheckRunsAgainAfterTheNextInterval()
    {
        // Arrange
        _api
            .Respond(HttpMethod.Get, QueuePath, string.Empty, HttpStatusCode.ServiceUnavailable)
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));
        Target.Start();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);
        _timeProvider.Advance(Interval);
        await _timeProvider.WaitForTimerAsync(2).WaitAsync(Patience, CancellationToken);

        // Act
        _timeProvider.Advance(Interval);
        await _timeProvider.WaitForTimerAsync(3).WaitAsync(Patience, CancellationToken);

        // Assert
        _api.Count(HttpMethod.Get, QueuePath).ShouldBe(2);
        LoggedCount(TopologyCheckFailedEventId).ShouldBe(1);
    }

    [Fact]
    public async Task DisposeStopsTheChecks()
    {
        // Arrange
        Target.Start();
        await _timeProvider.WaitForTimerAsync(1).WaitAsync(Patience, CancellationToken);

        // Act
        await Target.DisposeAsync();
        _timeProvider.Advance(Interval);

        // Assert
        _api.Requests.ShouldBeEmpty();
    }

    public sealed record OrderPlaced(int Id);

    public sealed class OrderPlacedConsumer : IConsumer<OrderPlaced>
    {
        public Task ConsumeAsync(IMessageContext<OrderPlaced> messageContext, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingLogger : ILogger<TopologyCheck>
    {
        private readonly ConcurrentQueue<EventId> _entries = new();

        public IReadOnlyCollection<EventId> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(eventId);
    }
}
