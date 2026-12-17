using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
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
    private const int TopologyCheckFailedEventId = 1502;
    private const int ConsumerDetailsUnavailableEventId = 1503;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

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

        _lazyTarget = new(() => new TopologyCheck(
            [_queue],
            GetMock<IConnection>().Object,
            _managementClient,
            _settings,
            _timeProvider,
            _logger));
    }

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
    public async Task CheckLooksForNoHoldingQueueWhenTheRecreateIsOff()
    {
        // Arrange
        _api.Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        _api.Count(HttpMethod.Get, HoldingQueuePath).ShouldBe(0);
    }

    [Fact]
    public async Task CheckDoesNotDeclareTheBindingsAgainWhileAHoldingQueueExists()
    {
        // Arrange
        _settings = _settings with { RecreateChangedQueues = true };
        _api
            .Respond(HttpMethod.Get, HoldingQueuePath, """{"name":"orders.Recreate"}""")
            .Respond(HttpMethod.Get, QueuePath, ConsumersJson("amq.ctag-other"));

        // Act
        await Target.CheckAsync(_queue, CancellationToken);

        // Assert
        GetMock<IChannel>().Verify(
            channel => channel.QueueBindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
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
