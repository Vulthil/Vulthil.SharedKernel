using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Vulthil.Messaging.Abstractions.Consumers;
using Vulthil.Messaging.RabbitMq.DeadLetters;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

/// <summary>
/// Pins the wire shape of every outgoing AMQP message: each test compares one <see cref="WireRow"/> — the route and the
/// properties that make up the message — against the shape its operation must have.
/// </summary>
public sealed class RabbitMqOutgoingMessagesTests : BaseUnitTestCase
{
    private const string OrdersExchange = "orders.exchange";
    private const string FaultExchange = "Fault.Exchange";
    private const string MessageUrn = "urn:message:Acme.Orders:OrderCreatedEvent";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void APublishGoesToTheMessageTypesExchangeAsAPersistentMessage()
    {
        // Arrange
        var context = new PublishContext();
        context.SetCorrelationId("order-42");
        context.SetResponseAddress(new Uri("queue:replies"));
        context.AddHeader("tenant", "acme");
        var configuration = NewConfiguration();

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, configuration, JsonOptions);

        // Assert
        WireRow.Of(publish.Message).ShouldBe(new WireRow(
            OrdersExchange, RoutingKey: "", Mandatory: false, configuration.Urn.AbsoluteUri, "application/json",
            CorrelationId: "order-42", ReplyTo: "replies", Persistent: true, Expiration: null, HasMessageId: true, HasTimestamp: true));
        publish.Operation.ShouldBe("publish");
        publish.Destination.ShouldBe(OrdersExchange);
        publish.Message.Properties.MessageId.ShouldBe(publish.Ids.MessageId);
        publish.Message.Properties.Headers.ShouldNotBeNull().ShouldContainKeyAndValue("tenant", "acme");
        var envelope = Envelope(publish.Message);
        envelope.MessageId.ShouldBe(publish.Ids.MessageId);
        envelope.CorrelationId.ShouldBe("order-42");
        envelope.RequestId.ShouldBeNull();
        envelope.Message.GetProperty("orderId").GetString().ShouldBe("A-1");
    }

    [Theory]
    [InlineData("from-context", "from-formatter", "from-context")]
    [InlineData(null, "from-formatter", "from-formatter")]
    [InlineData(null, null, "")]
    public void APublishOrARequestIsRoutedByTheContextKeyElseTheFormatterElseTheEmptyKey(string? contextKey, string? formatterKey, string expected)
    {
        // Arrange
        var publishContext = new PublishContext();
        var requestContext = new RequestContext();
        if (contextKey is not null)
        {
            publishContext.SetRoutingKey(contextKey);
            requestContext.SetRoutingKey(contextKey);
        }

        var configuration = NewConfiguration();
        if (formatterKey is not null)
        {
            configuration.RoutingKeyFormatter = _ => formatterKey;
        }

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), publishContext, configuration, JsonOptions);
        var request = RabbitMqOutgoingMessages.Request(new OrderPlaced("A-1"), requestContext, configuration, "request-1", "reply-queue", TimeSpan.FromSeconds(5), JsonOptions);

        // Assert
        publish.Message.RoutingKey.ShouldBe(expected);
        request.Message.RoutingKey.ShouldBe(expected);
    }

    [Theory]
    [InlineData("from-context", "from-formatter", "from-context")]
    [InlineData(null, "from-formatter", "from-formatter")]
    public void TheCorrelationIdIsTheContextsElseTheFormatters(string? contextId, string formatterId, string expected)
    {
        // Arrange
        var context = new PublishContext();
        if (contextId is not null)
        {
            context.SetCorrelationId(contextId);
        }

        var configuration = NewConfiguration();
        configuration.CorrelationIdFormatter = _ => formatterId;

        // Act
        var ids = RabbitMqOutgoingMessages.ResolveIds(new OrderPlaced("A-1"), context, configuration);

        // Assert
        ids.CorrelationId.ShouldBe(expected);
    }

    [Fact]
    public void WithoutAContextOrFormatterValueTheIdsAreFresh()
    {
        // Act
        var first = RabbitMqOutgoingMessages.ResolveIds(new OrderPlaced("A-1"), new PublishContext(), NewConfiguration());
        var second = RabbitMqOutgoingMessages.ResolveIds(new OrderPlaced("A-1"), new PublishContext(), NewConfiguration());

        // Assert
        first.CorrelationId.ShouldNotBeNullOrEmpty();
        first.MessageId.ShouldNotBeNullOrEmpty();
        first.CorrelationId.ShouldNotBe(second.CorrelationId);
        first.MessageId.ShouldNotBe(second.MessageId);
    }

    [Fact]
    public void ASendGoesToItsQueueThroughTheDefaultExchangeAndIgnoresTheRoutingKeyFormatter()
    {
        // Arrange
        var context = new PublishContext();
        context.SetCorrelationId("order-42");
        var configuration = NewConfiguration();
        configuration.RoutingKeyFormatter = _ => "ignored";

        // Act
        var send = RabbitMqOutgoingMessages.Send(new OrderPlaced("A-1"), context, configuration, "billing", JsonOptions);

        // Assert
        WireRow.Of(send.Message).ShouldBe(new WireRow(
            Exchange: "", RoutingKey: "billing", Mandatory: true, configuration.Urn.AbsoluteUri, "application/json",
            CorrelationId: "order-42", ReplyTo: null, Persistent: true, Expiration: null, HasMessageId: true, HasTimestamp: true));
        send.Operation.ShouldBe("send");
        send.Destination.ShouldBe("billing");
    }

    [Theory]
    [InlineData(1_893_456_000_000L)]
    [InlineData("1893456000000")]
    public void ADeliveryTimeGoesOnTheWireAsA64BitNumberBecauseTheBrokerReadsNoOtherType(object header)
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader(MessageHeaders.DeliveryTime, header);

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);
        var send = RabbitMqOutgoingMessages.Send(new OrderPlaced("A-1"), context, NewConfiguration(), "billing", JsonOptions);

        // Assert
        publish.Message.Properties.Headers.ShouldNotBeNull()[MessageHeaders.DeliveryTime].ShouldBeOfType<long>().ShouldBe(1_893_456_000_000L);
        send.Message.Properties.Headers.ShouldNotBeNull()[MessageHeaders.DeliveryTime].ShouldBeOfType<long>().ShouldBe(1_893_456_000_000L);
    }

    [Fact]
    public void AJsonObjectHeaderGoesOnTheWireAsATableOfAmqpValuesOnEveryLevel()
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("customer", Json("""
            {"name":"Acme","level":3,"id":5000000000,"ratio":1.5,"active":true,"blocked":false,"parent":null,"address":{"zip":"1000"},"tags":["vip",{"rank":1}]}
            """));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        var table = WireHeader(publish, "customer").ShouldBeOfType<Dictionary<string, object?>>();
        table.Keys.ShouldBe(["name", "level", "id", "ratio", "active", "blocked", "parent", "address", "tags"]);
        table["name"].ShouldBeOfType<string>().ShouldBe("Acme");
        table["level"].ShouldBeOfType<int>().ShouldBe(3);
        table["id"].ShouldBeOfType<long>().ShouldBe(5_000_000_000L);
        table["ratio"].ShouldBeOfType<double>().ShouldBe(1.5);
        table["active"].ShouldBeOfType<bool>().ShouldBeTrue();
        table["blocked"].ShouldBeOfType<bool>().ShouldBeFalse();
        table["parent"].ShouldBeNull();
        table["address"].ShouldBeOfType<Dictionary<string, object?>>().ShouldContainKeyAndValue("zip", "1000");
        var tags = table["tags"].ShouldBeOfType<List<object?>>();
        tags[0].ShouldBe("vip");
        tags[1].ShouldBeOfType<Dictionary<string, object?>>().ShouldContainKeyAndValue("rank", 1);
    }

    [Fact]
    public void AJsonHeaderIsConvertedForAPublishASendAndARequest()
    {
        // Arrange
        var publishContext = new PublishContext();
        publishContext.AddHeader("tags", Json("""["vip",2]"""));
        var requestContext = new RequestContext();
        requestContext.AddHeader("tags", Json("""["vip",2]"""));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), publishContext, NewConfiguration(), JsonOptions);
        var send = RabbitMqOutgoingMessages.Send(new OrderPlaced("A-1"), publishContext, NewConfiguration(), "billing", JsonOptions);
        var request = RabbitMqOutgoingMessages.Request(new OrderPlaced("A-1"), requestContext, NewConfiguration(), "request-1", "reply-queue", TimeSpan.FromSeconds(5), JsonOptions);

        // Assert
        WireHeader(publish, "tags").ShouldBeOfType<List<object?>>().ShouldBe(["vip", 2]);
        WireHeader(send, "tags").ShouldBeOfType<List<object?>>().ShouldBe(["vip", 2]);
        WireHeader(request, "tags").ShouldBeOfType<List<object?>>().ShouldBe(["vip", 2]);
    }

    [Theory]
    [InlineData("\"acme\"", "acme")]
    [InlineData("42", 42)]
    [InlineData("true", true)]
    [InlineData("null", null)]
    public void AJsonPrimitiveHeaderGoesOnTheWireAsTheValueItHolds(string json, object? expected)
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("value", Json(json));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        WireHeader(publish, "value").ShouldBe(expected);
    }

    [Fact]
    public void AJsonObjectHeaderThatRepeatsANameGoesOnTheWireWithTheLastValue()
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("customer", Json("""{"name":"Old","name":"New"}"""));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        WireHeader(publish, "customer").ShouldBeOfType<Dictionary<string, object?>>().ShouldContainKeyAndValue("name", "New");
    }

    [Fact]
    public void AJsonHeaderStaysJsonInTheEnvelope()
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("customer", Json("""{"name":"Acme","tags":["vip",1.50]}"""));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        Envelope(publish.Message).Headers.ShouldNotBeNull()["customer"].ShouldBeOfType<JsonElement>()
            .GetRawText().ShouldBe("""{"name":"Acme","tags":["vip",1.50]}""");
    }

    [Fact]
    public void AHeaderOfATypeTheClientWritesGoesOnTheWireUnchanged()
    {
        // Arrange
        object?[] values =
        [
            null, "acme", true, (byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1U, 1L, 1.5F, 1.5, 19.95m, 2_147_483_647m, -2_147_483_647m,
            new byte[] { 1 }, new AmqpTimestamp(1), new BinaryTableValue([1]),
        ];
        var context = new PublishContext();
        context.AddHeaders(values.Select((value, index) => KeyValuePair.Create($"header-{index}", value)));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        publish.Message.Properties.Headers.ShouldNotBeNull().Values.ShouldBe(values);
    }

    [Fact]
    public void AHeaderOfATypeTheClientCannotWriteGoesOnTheWireInItsJsonForm()
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("batch", Guid.Parse("11111111-2222-3333-4444-555555555555"));
        context.AddHeader("day", new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        context.AddHeader("source", new Uri("https://example.test/orders"));
        context.AddHeader("position", 5_000_000_000UL);
        context.AddHeader("total", 42_949_672.96m);
        context.AddHeader("regions", new HashSet<string> { "eu" });
        context.AddHeader("order", new OrderPlaced("A-1"));

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        WireHeader(publish, "batch").ShouldBe("11111111-2222-3333-4444-555555555555");
        WireHeader(publish, "day").ShouldBe("2030-01-02T03:04:05+00:00");
        WireHeader(publish, "source").ShouldBe("https://example.test/orders");
        WireHeader(publish, "position").ShouldBeOfType<long>().ShouldBe(5_000_000_000L);
        WireHeader(publish, "total").ShouldBeOfType<double>().ShouldBe(42_949_672.96);
        WireHeader(publish, "regions").ShouldBeOfType<List<object?>>().ShouldBe(["eu"]);
        WireHeader(publish, "order").ShouldBeOfType<Dictionary<string, object?>>().ShouldContainKeyAndValue("orderId", "A-1");
    }

    [Fact]
    public void ADecimalHeaderWithMoreDigitsThanAnAmqpDecimalHoldsGoesOnTheWireAsAnotherNumberType()
    {
        // Arrange
        var context = new PublishContext();
        context.AddHeader("first", 2_147_483_648m);
        context.AddHeader("last", 4_294_967_295m);
        context.AddHeader("negative", -3_000_000_000m);
        context.AddHeader("fraction", 21_474_836.48m);

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        WireHeader(publish, "first").ShouldBeOfType<long>().ShouldBe(2_147_483_648L);
        WireHeader(publish, "last").ShouldBeOfType<long>().ShouldBe(4_294_967_295L);
        WireHeader(publish, "negative").ShouldBeOfType<long>().ShouldBe(-3_000_000_000L);
        WireHeader(publish, "fraction").ShouldBeOfType<double>().ShouldBe(21_474_836.48);
    }

    [Fact]
    public void AValueInsideADictionaryOrAListHeaderFollowsTheSameRules()
    {
        // Arrange
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var context = new PublishContext();
        context.AddHeader("batches", new Dictionary<Guid, object?> { [id] = new List<object?> { id, 7L, Json("""{"rank":1}""") } });

        // Act
        var publish = RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        var table = WireHeader(publish, "batches").ShouldBeOfType<Dictionary<string, object?>>();
        var list = table[id.ToString()].ShouldBeOfType<List<object?>>();
        list[0].ShouldBe(id.ToString());
        list[1].ShouldBeOfType<long>().ShouldBe(7L);
        list[2].ShouldBeOfType<Dictionary<string, object?>>().ShouldContainKeyAndValue("rank", 1);
    }

    [Fact]
    public void AHeaderThatContainsItselfFailsThePublish()
    {
        // Arrange
        var cycle = new Dictionary<string, object?>();
        cycle["self"] = cycle;
        var context = new PublishContext();
        context.AddHeader("cycle", cycle);

        // Act
        var publish = () => RabbitMqOutgoingMessages.Publish(new OrderPlaced("A-1"), context, NewConfiguration(), JsonOptions);

        // Assert
        publish.ShouldThrow<JsonException>();
    }

    [Fact]
    public void ARetryDropsTheDeliveryTimeSoOnlyTheRetryDelayCounts()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties
        {
            Headers = new Dictionary<string, object?> { [MessageHeaders.DeliveryTime] = 1_893_456_000_000L },
        });

        // Act
        var retry = RabbitMqOutgoingMessages.Retry(delivery, "orders", retryCount: 1, ["orders:OrderPlaced"], TimeSpan.FromSeconds(3));

        // Assert
        retry.Properties.Headers.ShouldNotBeNull().ShouldNotContainKey(MessageHeaders.DeliveryTime);
        delivery.BasicProperties.Headers.ShouldNotBeNull().ShouldContainKey(MessageHeaders.DeliveryTime);
    }

    [Fact]
    public void ARequestCarriesItsRequestIdAsTheCorrelationIdAndExpiresAfterTheTimeout()
    {
        // Arrange
        var context = new RequestContext();
        context.SetCorrelationId("order-42");
        var configuration = NewConfiguration();

        // Act
        var request = RabbitMqOutgoingMessages.Request(new OrderPlaced("A-1"), context, configuration, "request-1", "reply-queue", TimeSpan.FromSeconds(5), JsonOptions);

        // Assert
        WireRow.Of(request.Message).ShouldBe(new WireRow(
            OrdersExchange, RoutingKey: "", Mandatory: false, configuration.Urn.AbsoluteUri, "application/json",
            CorrelationId: "request-1", ReplyTo: "reply-queue", Persistent: false, Expiration: "5000", HasMessageId: true, HasTimestamp: true));
        request.Operation.ShouldBe("request");
        request.Ids.CorrelationId.ShouldBe("order-42");
        var envelope = Envelope(request.Message);
        envelope.RequestId.ShouldBe("request-1");
        envelope.CorrelationId.ShouldBe("order-42");
    }

    [Fact]
    public void ARequestRepliesToTheContextsResponseAddressInsteadOfTheReplyQueue()
    {
        // Arrange
        var context = new RequestContext();
        context.SetResponseAddress(new Uri("queue:custom-replies"));

        // Act
        var request = RabbitMqOutgoingMessages.Request(new OrderPlaced("A-1"), context, NewConfiguration(), "request-1", "reply-queue", TimeSpan.FromSeconds(5), JsonOptions);

        // Assert
        request.Message.Properties.ReplyTo.ShouldBe("custom-replies");
    }

    [Fact]
    public void ARequestThatWaitsIndefinitelyNeverExpires()
    {
        // Act
        var request = RabbitMqOutgoingMessages.Request(new OrderPlaced("A-1"), new RequestContext(), NewConfiguration(), "request-1", "reply-queue", Timeout.InfiniteTimeSpan, JsonOptions);

        // Assert
        request.Message.Properties.Expiration.ShouldBeNull();
    }

    [Fact]
    public void ARetryRePublishesTheDeliveryToTheRetryExchangeWithTheRoundTheHandlersAndTheDelayAsTtl()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties
        {
            Type = MessageUrn,
            MessageId = "message-1",
            CorrelationId = "order-42",
            Headers = new Dictionary<string, object?> { ["tenant"] = "acme" },
        });

        // Act
        var retry = RabbitMqOutgoingMessages.Retry(delivery, "orders", retryCount: 2, ["orders:OrderPlaced"], TimeSpan.FromSeconds(3));

        // Assert
        WireRow.Of(retry).ShouldBe(new WireRow(
            "orders.Retry", RoutingKey: "order.placed", Mandatory: true, MessageUrn, ContentType: null,
            CorrelationId: "order-42", ReplyTo: null, Persistent: false, Expiration: "3000", HasMessageId: true, HasTimestamp: false));
        retry.Properties.MessageId.ShouldBe("message-1");
        var headers = retry.Properties.Headers.ShouldNotBeNull();
        headers[RabbitMqConstants.RetryCountHeader].ShouldBe(2);
        RabbitMqConstants.GetRetryHandlerIdentities(headers).ShouldBe(["orders:OrderPlaced"]);
        headers.ShouldContainKeyAndValue("tenant", "acme");
        delivery.BasicProperties.Headers.ShouldNotBeNull().ShouldNotContainKey(RabbitMqConstants.RetryCountHeader);
        retry.Body.ToArray().ShouldBe(delivery.Body.ToArray());
    }

    [Fact]
    public void ARetryHasNoUserIdBecauseTheBrokerRefusesTheUserIdOfAnotherPublisher()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties { Type = MessageUrn, UserId = "publisher" });

        // Act
        var retry = RabbitMqOutgoingMessages.Retry(delivery, "orders", retryCount: 1, ["orders:OrderPlaced"], TimeSpan.FromSeconds(3));

        // Assert
        retry.Properties.IsUserIdPresent().ShouldBeFalse();
        delivery.BasicProperties.UserId.ShouldBe("publisher");
    }

    [Fact]
    public void ARetryOfADeliveryWithoutATypeNamesTheExchangeItCameThroughAsItsType()
    {
        // Act
        var retry = RabbitMqOutgoingMessages.Retry(Delivery(new BasicProperties()), "orders", retryCount: 1, ["orders:OrderPlaced"], TimeSpan.FromSeconds(3));

        // Assert
        retry.Properties.Type.ShouldBe(OrdersExchange);
    }

    [Fact]
    public void AReplayGoesToTheQueuesOwnExchangeAsANewPersistentDeliveryWithTheIdentityOfTheDeadLetter()
    {
        // Arrange
        var deadLetter = DeadLetter(new BasicProperties
        {
            Type = MessageUrn,
            MessageId = "message-1",
            CorrelationId = "order-42",
            Expiration = "3000",
            UserId = "publisher",
            Headers = new Dictionary<string, object?>
            {
                ["tenant"] = "acme",
                [MessageHeaders.DeliveryTime] = 1_893_456_000_000L,
                [RabbitMqConstants.RetryCountHeader] = 3,
                [RabbitMqConstants.RetryHandlersHeader] = "[]",
                ["x-death"] = new List<object?>(),
                ["x-first-death-queue"] = "orders",
                ["x-first-death-exchange"] = OrdersExchange,
                ["x-first-death-reason"] = "rejected",
                ["x-last-death-queue"] = "orders",
                ["x-last-death-exchange"] = OrdersExchange,
                ["x-last-death-reason"] = "rejected",
                ["x-delivery-count"] = 1L,
                ["x-acquired-count"] = 1L,
            },
        });

        // Act
        var replay = RabbitMqOutgoingMessages.Replay(deadLetter, "orders");

        // Assert
        WireRow.Of(replay).ShouldBe(new WireRow(
            "orders", RoutingKey: "order.placed", Mandatory: true, MessageUrn, ContentType: null,
            CorrelationId: "order-42", ReplyTo: null, Persistent: true, Expiration: null, HasMessageId: true, HasTimestamp: false));
        replay.Properties.MessageId.ShouldBe("message-1");
        replay.Properties.UserId.ShouldBeNull();
        replay.Properties.Headers.ShouldNotBeNull().Keys.ShouldBe(["tenant"]);
        replay.Body.ToArray().ShouldBe(deadLetter.Message.Body.ToArray());
    }

    [Theory]
    [InlineData(OrdersExchange, OrdersExchange)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AReplayOfADeadLetterWithoutATypeNamesTheExchangeItCameThroughAsItsType(string? exchange, string? expectedType)
    {
        // Act
        var replay = RabbitMqOutgoingMessages.Replay(DeadLetter(new BasicProperties(), exchange), "orders");

        // Assert
        replay.Properties.Type.ShouldBe(expectedType);
    }

    [Fact]
    public void ACopyForTheDeadLetterQueueKeepsEveryHeaderExceptTheDeliveryTimeAndTheQueuesOwnCounts()
    {
        // Arrange
        var deadLetter = DeadLetter(new BasicProperties
        {
            Type = MessageUrn,
            MessageId = "message-1",
            UserId = "publisher",
            Persistent = true,
            Headers = new Dictionary<string, object?>
            {
                [MessageHeaders.DeliveryTime] = 1_893_456_000_000L,
                [RabbitMqConstants.RetryCountHeader] = 3,
                ["x-death"] = new List<object?>(),
                ["x-first-death-queue"] = "invoices",
                ["x-delivery-count"] = 2L,
                ["x-acquired-count"] = 2L,
            },
        });

        // Act
        var copy = RabbitMqOutgoingMessages.KeepDeadLettered(deadLetter, "shared.Error");

        // Assert
        WireRow.Of(copy).ShouldBe(new WireRow(
            Exchange: "", RoutingKey: "shared.Error", Mandatory: true, MessageUrn, ContentType: null,
            CorrelationId: null, ReplyTo: null, Persistent: true, Expiration: null, HasMessageId: true, HasTimestamp: false));
        copy.Properties.UserId.ShouldBeNull();
        copy.Properties.Headers.ShouldNotBeNull().Keys.ShouldBe([RabbitMqConstants.RetryCountHeader, "x-death", "x-first-death-queue"], ignoreOrder: true);
    }

    [Fact]
    public void AFaultGoesToTheFaultExchangeWithThePayloadAsDelivered()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties { Type = MessageUrn, CorrelationId = "order-42" });
        var envelopeMessage = JsonSerializer.SerializeToElement(new { orderId = "A-1", extra = "kept" });

        // Act
        var fault = RabbitMqOutgoingMessages.Fault(NewFault(), envelopeMessage, delivery, FaultExchange, MessageUrn, JsonOptions);

        // Assert
        WireRow.Of(fault).ShouldBe(new WireRow(
            FaultExchange, RoutingKey: MessageUrn, Mandatory: false, $"Fault<{MessageUrn}>", "application/json",
            CorrelationId: "order-42", ReplyTo: null, Persistent: false, Expiration: null, HasMessageId: true, HasTimestamp: true));
        fault.Properties.Headers.ShouldBeNull();
        var published = JsonSerializer.Deserialize<Fault<JsonElement>>(fault.Body.Span, JsonOptions).ShouldNotBeNull();
        published.Message.GetProperty("extra").GetString().ShouldBe("kept");
        published.ExceptionMessage.ShouldBe("boom");
    }

    [Fact]
    public void AFaultOfABareDeliveryCarriesTheWholeBody()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties { Type = MessageUrn }, JsonSerializer.SerializeToUtf8Bytes(new { orderId = "B-2" }));

        // Act
        var fault = RabbitMqOutgoingMessages.Fault(NewFault(), envelopeMessage: null, delivery, FaultExchange, MessageUrn, JsonOptions);

        // Assert
        var published = JsonSerializer.Deserialize<Fault<JsonElement>>(fault.Body.Span, JsonOptions).ShouldNotBeNull();
        published.Message.GetProperty("orderId").GetString().ShouldBe("B-2");
    }

    [Fact]
    public void ResolveFaultRouteBroadcastsToTheFaultExchangeWhenNoFaultAddressIsPresent()
    {
        // Act
        var (exchange, routingKey) = RabbitMqOutgoingMessages.ResolveFaultRoute(faultAddress: null, FaultExchange, MessageUrn);

        // Assert
        exchange.ShouldBe(FaultExchange);
        routingKey.ShouldBe(MessageUrn);
    }

    [Fact]
    public void ResolveFaultRouteRoutesPointToPointThroughTheDefaultExchangeWhenFaultAddressIsPresent()
    {
        // Act
        var (exchange, routingKey) = RabbitMqOutgoingMessages.ResolveFaultRoute(new Uri("queue:order-faults"), FaultExchange, MessageUrn);

        // Assert
        exchange.ShouldBe(string.Empty);
        routingKey.ShouldBe("order-faults");
    }

    [Fact]
    public void AFaultGoesToTheFaultAddressOfItsOriginalContextNotToOneInTheDeliveryHeaders()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties
        {
            Type = MessageUrn,
            Headers = new Dictionary<string, object?> { ["FaultAddress"] = Encoding.UTF8.GetBytes("queue:header-faults") },
        });

        // Act
        var fault = RabbitMqOutgoingMessages.Fault(
            NewFault(new Uri("queue:order-faults")), envelopeMessage: null, delivery, FaultExchange, MessageUrn, JsonOptions);

        // Assert
        fault.Exchange.ShouldBe(string.Empty);
        fault.RoutingKey.ShouldBe("order-faults");
    }

    [Fact]
    public void AReplyGoesToTheReplyToQueueUnderTheRequestsCorrelationId()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties { Type = MessageUrn, CorrelationId = "request-1", ReplyTo = "reply-queue" });
        var reply = new MessageEnvelope
        {
            MessageId = "reply-1",
            MessageType = new Uri("urn:message:Acme.Orders:OrderAccepted"),
            Message = JsonSerializer.SerializeToElement(new { accepted = true }),
        };

        // Act
        var replyMessage = RabbitMqOutgoingMessages.Reply(reply, delivery, JsonOptions).ShouldNotBeNull();

        // Assert
        WireRow.Of(replyMessage).ShouldBe(new WireRow(
            Exchange: "", RoutingKey: "reply-queue", Mandatory: true, "urn:message:Acme.Orders:OrderAccepted", "application/json",
            CorrelationId: "request-1", ReplyTo: null, Persistent: false, Expiration: null, HasMessageId: true, HasTimestamp: true));
        replyMessage.Properties.MessageId.ShouldBe("reply-1");
    }

    [Fact]
    public void ARequestWithoutAReplyToGetsNoReply()
    {
        // Arrange
        var delivery = Delivery(new BasicProperties { Type = MessageUrn, CorrelationId = "request-1" });
        var reply = new MessageEnvelope { MessageType = new Uri("urn:message:Acme.Orders:OrderAccepted"), Message = JsonSerializer.SerializeToElement(new { }) };

        // Act
        var replyMessage = RabbitMqOutgoingMessages.Reply(reply, delivery, JsonOptions);

        // Assert
        replyMessage.ShouldBeNull();
    }

    private static MessageConfiguration NewConfiguration() => new(OrdersExchange);

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static object? WireHeader(RabbitMqProducedMessage message, string name) =>
        message.Message.Properties.Headers.ShouldNotBeNull()[name];

    private static MessageEnvelope Envelope(RabbitMqOutgoingMessage message) =>
        JsonSerializer.Deserialize<MessageEnvelope>(message.Body.Span, JsonOptions).ShouldNotBeNull();

    private static Fault<OrderPlaced> NewFault(Uri? faultAddress = null) => new()
    {
        Message = new OrderPlaced("A-1"),
        ExceptionMessage = "boom",
        StackTrace = null,
        ExceptionType = typeof(InvalidOperationException).FullName!,
        FaultedAt = DateTimeOffset.UnixEpoch,
        OriginalContext = new MessageContextSnapshot { CorrelationId = "order-42", FaultAddress = faultAddress },
    };

    private static BasicDeliverEventArgs Delivery(BasicProperties properties, byte[]? body = null) =>
        new("consumer-tag", 1, false, OrdersExchange, "order.placed", properties, body ?? JsonSerializer.SerializeToUtf8Bytes(new { orderId = "A-1" }), CancellationToken.None);

    private static RabbitMqDeadLetter DeadLetter(BasicProperties properties, string? exchange = OrdersExchange) =>
        new(
            new BasicGetResult(1, redelivered: false, "orders.Error", "order.placed", messageCount: 0, properties, "{}"u8.ToArray()),
            "orders",
            exchange,
            "order.placed",
            ReturnCount: 0);

    public sealed record OrderPlaced(string OrderId);

    /// <summary>
    /// The route and the properties of an outgoing message, compared as one row. The message id and the timestamp are
    /// fresh on every build, so the row records only whether they are present.
    /// </summary>
    internal sealed record WireRow(
        string Exchange,
        string RoutingKey,
        bool Mandatory,
        string? Type,
        string? ContentType,
        string? CorrelationId,
        string? ReplyTo,
        bool Persistent,
        string? Expiration,
        bool HasMessageId,
        bool HasTimestamp)
    {
        public static WireRow Of(RabbitMqOutgoingMessage message) => new(
            message.Exchange,
            message.RoutingKey,
            message.Mandatory,
            message.Properties.Type,
            message.Properties.ContentType,
            message.Properties.CorrelationId,
            message.Properties.ReplyTo,
            message.Properties.Persistent,
            message.Properties.Expiration,
            !string.IsNullOrEmpty(message.Properties.MessageId),
            message.Properties.Timestamp.UnixTime > 0);
    }
}
