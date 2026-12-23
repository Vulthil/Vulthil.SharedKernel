using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vulthil.Results;

/// <summary>
/// The JSON converter of <see cref="Outcome{TValue, TError}"/>. It converts nothing: writing and reading an outcome both
/// throw a <see cref="NotSupportedException"/>.
/// </summary>
/// <remarks>
/// The JSON of a failed outcome looks like a normal payload, so an endpoint that returns the outcome itself would
/// answer an error with a <c>200</c>. The default JSON is also different on .NET 10 and .NET 11, and cannot be read back.
/// To give an outcome a JSON form, add a converter for it to <see cref="JsonSerializerOptions.Converters"/>, which takes
/// precedence over this one.
/// </remarks>
public sealed class OutcomeJsonConverter : JsonConverter<IOutcome>
{
    private const string NotSupportedMessage =
        "An Outcome cannot be converted to or from JSON. Return ToIResult() or ToActionResult(this) from an endpoint, use Match " +
        "to choose what to write, or add a JsonConverter for the outcome to JsonSerializerOptions.Converters.";

    /// <inheritdoc />
    public override bool CanConvert(Type typeToConvert) => typeof(IOutcome).IsAssignableFrom(typeToConvert);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always.</exception>
    public override IOutcome Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException(NotSupportedMessage);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always.</exception>
    public override void Write(Utf8JsonWriter writer, IOutcome value, JsonSerializerOptions options) =>
        throw new NotSupportedException(NotSupportedMessage);
}
