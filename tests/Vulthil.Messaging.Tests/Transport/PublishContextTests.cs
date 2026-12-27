using System.Text.Json;
using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.Messaging.Transport;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Tests.Transport;

public sealed class PublishContextTests : BaseUnitTestCase<PublishContext>
{
    private sealed record TestMessage(string Content);

    [Fact]
    public void FaultAddressRoundTripsThroughGetterForQueueUri()
    {
        // Arrange
        var address = new Uri("queue:order-faults");

        // Act
        Target.SetFaultAddress(address);

        // Assert
        Target.FaultAddress.ShouldBe(address);
    }

    [Fact]
    public void ResponseAddressRoundTripsThroughGetterForQueueUri()
    {
        // Arrange
        var address = new Uri("queue:order-replies");

        // Act
        Target.SetResponseAddress(address);

        // Assert
        Target.ResponseAddress.ShouldBe(address);
    }

    [Fact]
    public void DestinationAddressRoundTripsThroughGetterForQueueUri()
    {
        // Arrange
        var address = new Uri("queue:orders");

        // Act
        Target.DestinationAddress = address;

        // Assert
        Target.DestinationAddress.ShouldBe(address);
    }

    [Fact]
    public void SourceAddressRoundTripsThroughGetterForAbsoluteAmqpUri()
    {
        // Arrange
        var address = new Uri("amqp://broker/source");

        // Act
        Target.SourceAddress = address;

        // Assert
        Target.SourceAddress.ShouldBe(address);
    }

    [Fact]
    public void FaultAddressIsNullWhenNotSet()
    {
        // Act & Assert
        Target.FaultAddress.ShouldBeNull();
    }

    [Fact]
    public void CreateEnvelopeWithQueueFaultAddressDoesNotThrowAndCarriesTheAddress()
    {
        // Arrange
        Target.SetFaultAddress(new Uri("queue:order-faults"));

        // Act
        var envelope = MessageEnvelopeFactory.Create(
            new TestMessage("payload"),
            Target,
            messageId: "msg-1",
            correlationId: "corr-1",
            urn: new Uri("urn:message:TestMessage"),
            jsonOptions: JsonSerializerOptions.Default);

        // Assert
        envelope.FaultAddress.ShouldBe("queue:order-faults");
    }

    [Fact]
    public void DeliveryTimeIsNullWhenNotSet()
    {
        // Act & Assert
        Target.DeliveryTime.ShouldBeNull();
    }

    [Fact]
    public void DeliveryTimeKeepsTheInstantOfATimeWithAnOffset()
    {
        // Arrange
        var deliveryTime = new DateTimeOffset(2030, 1, 1, 8, 0, 0, 125, TimeSpan.FromHours(2));

        // Act
        Target.SetDeliveryTime(deliveryTime);

        // Assert
        Target.DeliveryTime.ShouldBe(deliveryTime);
        Target.Headers[MessageHeaders.DeliveryTime].ShouldBe(deliveryTime.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(-1L)]
    public void DeliveryTimeRoundsUpToAWholeMillisecondSoTheMessageIsNeverEarly(long ticks)
    {
        // Arrange
        var wholeMilliseconds = DateTimeOffset.UnixEpoch.AddDays(-1);

        // Act
        Target.SetDeliveryTime(wholeMilliseconds.AddTicks(ticks));

        // Assert
        Target.DeliveryTime.ShouldBe(ticks > 0 ? wholeMilliseconds.AddMilliseconds(1) : wholeMilliseconds);
    }

    [Fact]
    public void DeliveryTimeAcceptsTheLastTimeThatExists()
    {
        // Act
        Target.SetDeliveryTime(DateTimeOffset.MaxValue);

        // Assert
        Target.DeliveryTime.ShouldNotBeNull().ToUnixTimeMilliseconds().ShouldBe(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(1_893_456_000_000L, 1_893_456_000_000L)]
    [InlineData(60_000, 60_000L)]
    [InlineData("1893456000000", 1_893_456_000_000L)]
    [InlineData("tomorrow", null)]
    [InlineData(long.MaxValue, null)]
    [InlineData(true, null)]
    [InlineData(null, null)]
    public void DeliveryTimeReadsAHeaderThatTheOutboxRestored(object? header, long? expectedMilliseconds)
    {
        // Act
        Target.AddHeader(MessageHeaders.DeliveryTime, header);

        // Assert
        (Target.DeliveryTime?.ToUnixTimeMilliseconds()).ShouldBe(expectedMilliseconds);
    }

    [Fact]
    public void ARequestRefusesADeliveryTimeBecauseItsCallerWaitsForTheReply()
    {
        // Arrange
        IRequestContext context = new RequestContext();

        // Act & Assert
        Should.Throw<NotSupportedException>(() => context.SetDeliveryTime(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void AddHeadersTakesTheReadOnlyHeadersOfAConsumedMessage()
    {
        // Arrange
        IReadOnlyDictionary<string, object?> consumedHeaders = new Dictionary<string, object?> { ["tenant"] = "acme" };

        // Act
        Target.AddHeaders(consumedHeaders);

        // Assert
        Target.Headers["tenant"].ShouldBe("acme");
    }
}
