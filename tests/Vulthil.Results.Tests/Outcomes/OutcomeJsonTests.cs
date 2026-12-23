using System.Text.Json;
using System.Text.Json.Serialization;
using Vulthil.xUnit;

namespace Vulthil.Results.Tests.Outcomes;

/// <summary>
/// Pins that an outcome never becomes JSON by accident, because a failed one would then look like a normal payload.
/// </summary>
public sealed partial class OutcomeJsonTests : BaseUnitTestCase
{
    private static readonly Outcome<Shipment, ShipmentNotFound> Successful = new Shipment(7);
    private static readonly Outcome<Shipment, ShipmentNotFound> Failed = new ShipmentNotFound();

    [Fact]
    public void WritingASuccessfulOutcomeThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize(Successful));

    [Fact]
    public void WritingAFailedOutcomeThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize(Failed));

    [Fact]
    public void WritingAnOutcomeAsAnObjectThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize<object>(Failed));

    [Fact]
    public void WritingATypeWithAnOutcomePropertyThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize(new Envelope(Failed)));

    [Fact]
    public void WritingANullableOutcomeThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize<Outcome<Shipment, ShipmentNotFound>?>(Failed));

    [Fact]
    public void WritingAnOutcomeWithGeneratedMetadataThrows() =>
        ShouldNameTheWayOut(() => JsonSerializer.Serialize(Failed, GeneratedContext.Default.OutcomeShipmentShipmentNotFound));

    [Theory]
    [InlineData("{}")]
    [InlineData("7")]
    [InlineData("""{"IsSuccess":true,"Value":{"Days":7}}""")]
    public void ReadingAnOutcomeThrows(string json) =>
        ShouldNameTheWayOut(() => JsonSerializer.Deserialize<Outcome<Shipment, ShipmentNotFound>>(json));

    [Fact]
    public void AConverterInTheOptionsReplacesTheGuard()
    {
        // Arrange
        var options = new JsonSerializerOptions { Converters = { new DaysConverter() } };

        // Act
        var json = JsonSerializer.Serialize(Successful, options);
        var outcome = JsonSerializer.Deserialize<Outcome<Shipment, ShipmentNotFound>>(json, options);

        // Assert
        json.ShouldBe("7");
        outcome.ShouldBe(Successful);
    }

    private static void ShouldNameTheWayOut(Action convert) =>
        Should.Throw<NotSupportedException>(convert).Message.ShouldContain("ToIResult()");

    public sealed record Shipment(int Days);

    [ErrorType(ErrorType.NotFound)]
    public sealed record ShipmentNotFound() : Error("Shipment.NotFound", "The shipment does not exist.");

    public sealed record Envelope(Outcome<Shipment, ShipmentNotFound> Outcome);

    [JsonSerializable(typeof(Outcome<Shipment, ShipmentNotFound>))]
    private sealed partial class GeneratedContext : JsonSerializerContext;

    private sealed class DaysConverter : JsonConverter<Outcome<Shipment, ShipmentNotFound>>
    {
        public override Outcome<Shipment, ShipmentNotFound> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new Shipment(reader.GetInt32());

        public override void Write(Utf8JsonWriter writer, Outcome<Shipment, ShipmentNotFound> value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.Match(shipment => shipment.Days, _ => 0, _ => 0));
    }
}
