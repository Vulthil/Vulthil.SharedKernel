using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Queues;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.Messaging.TestHarness.Tests;

public sealed class HarnessRoutingKeyTests : BaseUnitTestCase
{
    private const string AreasQueue = "areas";
    private const string PricesQueue = "prices";
    private const string LanesQueue = "lanes";

    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly ConsumerLog _log = new();
    private readonly InvalidOperationException _failure = new("failed");
    private IHost? _host;

    private IServiceProvider Services => _host.ShouldNotBeNull().Services;
    private ITestHarness Harness => Services.GetRequiredService<ITestHarness>();

    protected override ValueTask DisposeAsyncCore()
    {
        _host?.Dispose();
        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(MessagingExchangeType.Fanout, "eu.*", "us.1", true)]
    [InlineData(MessagingExchangeType.Fanout, "eu.*", null, true)]
    [InlineData(MessagingExchangeType.Headers, "eu.*", "us.1", true)]
    [InlineData(MessagingExchangeType.Direct, "eu", "eu", true)]
    [InlineData(MessagingExchangeType.Direct, "eu", "EU", false)]
    [InlineData(MessagingExchangeType.Direct, "eu", "us", false)]
    [InlineData(MessagingExchangeType.Direct, "eu", null, false)]
    [InlineData(MessagingExchangeType.Direct, "eu.*", "eu.1", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "eu.1", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "eu.", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "us.1", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "EU.1", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "eu", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.*", "eu.1.2", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.#", "eu", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.#", "eu.1.2", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.#", "us.1", false)]
    [InlineData(MessagingExchangeType.Topic, "eu.#.paid", "eu.paid", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.#.paid", "eu.1.2.paid", true)]
    [InlineData(MessagingExchangeType.Topic, "eu.#.paid", "eu.1.late", false)]
    [InlineData(MessagingExchangeType.Topic, "*.#.paid", "paid", false)]
    [InlineData(MessagingExchangeType.Topic, "#", null, true)]
    [InlineData(MessagingExchangeType.Topic, "*", null, false)]
    public async Task APublishReachesAQueueOnlyWhenItsRoutingKeyMatchesTheSubscription(MessagingExchangeType exchangeType, string pattern, string? routingKey, bool delivered)
    {
        // Arrange
        Compose(exchangeType, queue => queue.Subscribe<AreaChanged>(pattern));

        // Act
        await PublishAsync(new AreaChanged("A-1"), routingKey);

        // Assert
        _log.Runs.ShouldBe(delivered ? [$"area:A-1:{routingKey}"] : []);
        Harness.Published<AreaChanged>().ShouldHaveSingleItem();
        Harness.Consumed<AreaChanged>().Count.ShouldBe(delivered ? 1 : 0);
        (await ReplayAsync(AreasQueue)).ShouldBe(0);
    }

    [Fact]
    public async Task AMessageThatMatchesSeveralSubscriptionsOfAQueueIsDeliveredOnce()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic, queue =>
        {
            queue.Subscribe<AreaChanged>("eu.*");
            queue.Subscribe<AreaChanged>("*.paid");
        });

        // Act
        await PublishAsync(new AreaChanged("both"), "eu.paid");
        await PublishAsync(new AreaChanged("second"), "us.paid");
        await PublishAsync(new AreaChanged("neither"), "us.late");

        // Assert
        _log.Runs.ShouldBe(["area:both:eu.paid", "area:second:us.paid"]);
    }

    [Theory]
    [InlineData(MessagingExchangeType.Fanout, true)]
    [InlineData(MessagingExchangeType.Headers, true)]
    [InlineData(MessagingExchangeType.Direct, false)]
    [InlineData(MessagingExchangeType.Topic, false)]
    public async Task AConsumerWithoutASubscriptionGetsAMessageWithAKeyOnlyWhenTheExchangeIgnoresKeys(MessagingExchangeType exchangeType, bool delivered)
    {
        // Arrange
        Compose(exchangeType);

        // Act
        await PublishAsync(new AreaChanged("without"), routingKey: null);
        await PublishAsync(new AreaChanged("with"), "eu.1");

        // Assert
        _log.Runs.ShouldBe(delivered ? ["area:without:", "area:with:eu.1"] : ["area:without:"]);
    }

    [Fact]
    public async Task ThePublishUsesTheRoutingKeyOfTheMessageConfigurationUnlessTheCallSetsOne()
    {
        // Arrange
        Compose(
            MessagingExchangeType.Topic,
            queue => queue.Subscribe<AreaChanged>("eu.*"),
            message => message.UseRoutingKey(area => $"eu.{area.Id}"));

        // Act
        await PublishAsync(new AreaChanged("A-1"), routingKey: null);
        await PublishAsync(new AreaChanged("A-2"), "eu.call");
        await PublishAsync(new AreaChanged("A-3"), "us.call");

        // Assert
        _log.Runs.ShouldBe(["area:A-1:eu.A-1", "area:A-2:eu.call"]);
    }

    [Fact]
    public async Task APublishWhoseRoutingKeyCannotBeMadeThrowsAndIsNotCaptured()
    {
        // Arrange
        Compose(MessagingExchangeType.Fanout, configureMessage: message => message.UseRoutingKey(_ => throw _failure));

        // Act
        var thrown = await Record.ExceptionAsync(() => PublishAsync(new AreaChanged("A-1"), routingKey: null));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _log.Runs.ShouldBeEmpty();
        Harness.Published<AreaChanged>().ShouldBeEmpty();
    }

    [Fact]
    public async Task AMessageThatNoQueueSubscribesToReachesNoQueueAndStillRunsItsStub()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic, queue => queue.Subscribe<AreaChanged>("eu.*"));
        Harness.Handle<Unsubscribed>(context => RecordStubAsync(context));
        Harness.Handle<AreaChanged>(context => RecordStubAsync(context));

        // Act
        await PublishAsync(new Unsubscribed("A-1"), "eu.1");
        await PublishAsync(new AreaChanged("A-1"), "us.1");

        // Assert
        _log.Runs.ShouldBe(["stub:eu.1", "stub:us.1"]);
        (await ReplayAsync(AreasQueue)).ShouldBe(0);
    }

    [Fact]
    public async Task AQueueGetsEveryMessageOfAnExchangeThatItSharesAndRejectsTheOnesWithoutAConsumer()
    {
        // Arrange
        Compose(MessagingExchangeType.Fanout, configureMessaging: messaging =>
            messaging.ConfigureMessage<Unsubscribed>(message => message.Exchange = typeof(AreaChanged).FullName!));

        // Act
        await PublishAsync(new Unsubscribed("A-1"), routingKey: null);

        // Assert
        _log.Runs.ShouldBeEmpty();
        (await ReplayAsync(AreasQueue)).ShouldBe(1);
    }

    [Fact]
    public async Task ASendIsNotFilteredAndItsRoutingKeyIsTheNameOfTheQueue()
    {
        // Arrange
        Compose(
            MessagingExchangeType.Topic,
            queue => queue.Subscribe<AreaChanged>("eu.*"),
            message => message.UseRoutingKey(_ => throw _failure));
        Harness.Handle<AreaChanged>(context => RecordStubAsync(context));

        // Act
        await SendAsync(AreasQueue, new AreaChanged("A-1"));
        await SendAsync("another-service", new AreaChanged("A-2"));

        // Assert
        _log.Runs.ShouldBe([$"area:A-1:{AreasQueue}", $"stub:{AreasQueue}", "stub:another-service"]);
    }

    [Fact]
    public async Task ARetryAndAReplayKeepTheRoutingKey()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic, queue =>
        {
            queue.Subscribe<AreaChanged>("eu.*");
            queue.UseRetry(retry => retry.Immediate(1));
        });
        _log.OnArea = () => throw _failure;

        // Act
        await PublishAsync(new AreaChanged("A-1"), "eu.1");
        var replayed = await ReplayAsync(AreasQueue);

        // Assert
        replayed.ShouldBe(1);
        _log.Runs.ShouldBe(["area:A-1:eu.1", "area:A-1:eu.1", "area:A-1:eu.1", "area:A-1:eu.1"]);
    }

    [Theory]
    [InlineData("eu.1", "area:A-1:eu.1")]
    [InlineData("us.1", null)]
    public async Task ADelayedPublishIsRoutedByItsKeyAtItsDeliveryTime(string routingKey, string? run)
    {
        // Arrange
        Compose(MessagingExchangeType.Topic, queue => queue.Subscribe<AreaChanged>("eu.*"));
        await PublishAsync(new AreaChanged("A-1"), routingKey, _timeProvider.GetUtcNow() + Delay);

        // Act
        _timeProvider.Advance(Delay);
        await Harness.WaitForDueMessagesAsync(CancellationToken);

        // Assert
        _log.Runs.ShouldBe(run is null ? [] : [run]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("area-faults")]
    public async Task AStubForAFaultGetsTheKeyThatRoutesTheFault(string? faultQueue)
    {
        // Arrange
        Compose(MessagingExchangeType.Fanout);
        var messageType = Services.GetRequiredService<IMessageConfigurationProvider>().GetUrn(typeof(AreaChanged)).AbsoluteUri;
        _log.OnArea = () => throw _failure;
        Harness.Handle<Fault<AreaChanged>>(context => RecordStubAsync(context));

        // Act
        await PublishAsync(new AreaChanged("A-1"), "eu.1", faultQueue: faultQueue);

        // Assert
        _log.Runs.ShouldBe(["area:A-1:eu.1", $"stub:{faultQueue ?? messageType}"]);
    }

    [Fact]
    public async Task ARequestReachesItsConsumerOnlyWithAMatchingRoutingKey()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic);

        // Act
        var matching = await RequestPriceAsync("price.eu");
        var other = await RequestPriceAsync("other");

        // Assert
        matching.Value.Amount.ShouldBe(1m);
        other.Error.Code.ShouldBe("Messaging.Request.Timeout");
        _log.Runs.ShouldBe(["price:price.eu"]);
    }

    [Fact]
    public async Task ARespondStubAnswersARequestWithAnyRoutingKey()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic);
        Harness.Respond<PriceRequest, Price>(context => new Price(context.RoutingKey.Length));

        // Act
        var result = await RequestPriceAsync("other");

        // Assert
        result.Value.Amount.ShouldBe("other".Length);
        _log.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestHasAnAddressForItsReply(bool withResponder)
    {
        // Arrange
        Compose(MessagingExchangeType.Topic);
        var respondedTo = new List<Uri?>();
        if (withResponder)
        {
            Harness.Respond<PriceRequest, Price>(context =>
            {
                respondedTo.Add(context.ResponseAddress);
                return new Price(1m);
            });
        }

        // Act
        await RequestPriceAsync("price.eu");
        await RequestPriceAsync("price.eu", new Uri("queue:own-replies"));

        // Assert
        var addresses = withResponder ? respondedTo : [.. _log.ResponseAddresses];
        addresses.Count.ShouldBe(2);
        addresses[0].ShouldNotBeNull().Scheme.ShouldBe("queue");
        addresses[1].ShouldBe(new Uri("queue:own-replies"));
    }

    [Fact]
    public async Task AOneWayMessageHasNoAddressForAReply()
    {
        // Arrange
        Compose(MessagingExchangeType.Topic);

        // Act
        await SendAsync(PricesQueue, new PriceRequest("sku-1"));

        // Assert
        _log.ResponseAddresses.ShouldHaveSingleItem().ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageWhosePartitionKeyCannotBeReadRunsNoConsumerIsKeptAndIsThrownToTheCaller(bool send)
    {
        // Arrange
        Compose(MessagingExchangeType.Fanout);
        _log.SelectLane = _ => throw _failure;

        // Act
        var thrown = await Record.ExceptionAsync(() => send
            ? SendAsync(LanesQueue, new LaneMessage("lane-1"))
            : PublishAsync(new LaneMessage("lane-1"), routingKey: null));

        // Assert
        thrown.ShouldBeSameAs(_failure);
        _log.Runs.ShouldBeEmpty();
        Harness.Published<Fault<LaneMessage>>().ShouldBeEmpty();
        _log.SelectLane = context => context.Message.Lane;
        (await ReplayAsync(LanesQueue)).ShouldBe(1);
        _log.Runs.ShouldBe(["lane:lane-1"]);
    }

    [Fact]
    public async Task ThePartitionKeyIsReadOnceFromTheMessageAndItsMetadataAndCanBeMissing()
    {
        // Arrange
        Compose(MessagingExchangeType.Fanout);
        var read = new List<string>();
        _log.SelectLane = context =>
        {
            read.Add($"{context.Message.Lane}:{context.RoutingKey}:{context.CorrelationId}");
            return null;
        };

        // Act
        await PublishAsync(new LaneMessage("lane-1"), "eu.1", correlationId: "order-1");

        // Assert
        read.ShouldBe(["lane-1:eu.1:order-1"]);
        _log.Runs.ShouldBe(["lane:lane-1"]);
    }

    private void Compose(
        MessagingExchangeType exchangeType,
        Action<IQueueConfigurator>? configureAreas = null,
        Action<MessageConfiguration<AreaChanged>>? configureMessage = null,
        Action<IMessagingConfigurator>? configureMessaging = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.AddMessaging(messaging =>
        {
            messaging.ConfigureMessage<AreaChanged>(message =>
            {
                message.ExchangeType = exchangeType;
                configureMessage?.Invoke(message);
            });
            messaging.ConfigureMessage<PriceRequest>(message => message.ExchangeType = MessagingExchangeType.Topic);
            messaging.UsePartitioner<LaneMessage>(2, context => _log.SelectLane(context));
            messaging.ConfigureQueue(AreasQueue, queue =>
            {
                queue.AddConsumer<AreaConsumer>();
                queue.UseDeadLetterQueue();
                configureAreas?.Invoke(queue);
            });
            messaging.ConfigureQueue(PricesQueue, queue =>
            {
                queue.AddRequestConsumer<PriceConsumer>();
                queue.Subscribe<PriceRequest>("price.*");
            });
            messaging.ConfigureQueue(LanesQueue, queue =>
            {
                queue.AddConsumer<LaneConsumer>();
                queue.UseDeadLetterQueue();
            });
            configureMessaging?.Invoke(messaging);
            messaging.UseTestHarness();
        });
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(_log);
        _host = builder.Build();
    }

    private Task PublishAsync<TMessage>(
        TMessage message,
        string? routingKey,
        DateTimeOffset? deliveryTime = null,
        string? faultQueue = null,
        string? correlationId = null)
        where TMessage : notnull
        => Services.GetRequiredService<IPublisher>().PublishAsync(
            message,
            context =>
            {
                if (routingKey is not null)
                {
                    context.SetRoutingKey(routingKey);
                }

                if (deliveryTime is { } time)
                {
                    context.SetDeliveryTime(time);
                }

                if (faultQueue is not null)
                {
                    context.SetFaultAddress(new Uri($"queue:{faultQueue}"));
                }

                if (correlationId is not null)
                {
                    context.SetCorrelationId(correlationId);
                }

                return ValueTask.CompletedTask;
            },
            CancellationToken);

    private async Task SendAsync<TMessage>(string queue, TMessage message)
        where TMessage : notnull
    {
        var endpoint = await Services.GetRequiredService<ISendEndpointProvider>().GetSendEndpointAsync(new Uri($"queue:{queue}"), CancellationToken);
        await endpoint.SendAsync(message, CancellationToken);
    }

    private Task<Result<Price>> RequestPriceAsync(string routingKey, Uri? responseAddress = null)
        => Services.GetRequiredService<IRequester>().RequestAsync<PriceRequest, Price>(
            new PriceRequest("sku-1"),
            context =>
            {
                context.SetRoutingKey(routingKey);
                if (responseAddress is not null)
                {
                    context.SetResponseAddress(responseAddress);
                }

                return ValueTask.CompletedTask;
            },
            CancellationToken);

    private Task<int> ReplayAsync(string queue)
        => Services.GetRequiredService<IDeadLetterReplayer>().ReplayAsync(queue, cancellationToken: CancellationToken);

    private Task RecordStubAsync(IMessageContext context)
    {
        _log.Runs.Enqueue($"stub:{context.RoutingKey}");
        return Task.CompletedTask;
    }

    public sealed record AreaChanged(string Id);
    public sealed record Unsubscribed(string Id);
    public sealed record PriceRequest(string Sku);
    public sealed record Price(decimal Amount);
    public sealed record LaneMessage(string Lane);

    public sealed class ConsumerLog
    {
        public ConcurrentQueue<string> Runs { get; } = new();

        public ConcurrentQueue<Uri?> ResponseAddresses { get; } = new();

        public Action OnArea { get; set; } = () => { };

        public Func<IMessageContext<LaneMessage>, string?> SelectLane { get; set; } = context => context.Message.Lane;
    }

    public sealed class AreaConsumer(ConsumerLog log) : IConsumer<AreaChanged>
    {
        public Task ConsumeAsync(IMessageContext<AreaChanged> messageContext, CancellationToken cancellationToken = default)
        {
            log.Runs.Enqueue($"area:{messageContext.Message.Id}:{messageContext.RoutingKey}");
            log.OnArea();
            return Task.CompletedTask;
        }
    }

    public sealed class PriceConsumer(ConsumerLog log) : IRequestConsumer<PriceRequest, Price>
    {
        public Task<Price> ConsumeAsync(IMessageContext<PriceRequest> messageContext, CancellationToken cancellationToken = default)
        {
            log.Runs.Enqueue($"price:{messageContext.RoutingKey}");
            log.ResponseAddresses.Enqueue(messageContext.ResponseAddress);
            return Task.FromResult(new Price(1m));
        }
    }

    public sealed class LaneConsumer(ConsumerLog log) : IConsumer<LaneMessage>
    {
        public Task ConsumeAsync(IMessageContext<LaneMessage> messageContext, CancellationToken cancellationToken = default)
        {
            log.Runs.Enqueue($"lane:{messageContext.Message.Lane}");
            return Task.CompletedTask;
        }
    }
}
