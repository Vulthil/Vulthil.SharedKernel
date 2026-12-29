using System.Collections;
using System.Text.Json;
using RabbitMQ.Client;

namespace Vulthil.Messaging.RabbitMq;

/// <summary>
/// Turns a header value into one the RabbitMQ client can write, because the client throws on any other type. A value of
/// a type the client writes passes through unchanged. Any other value (a <see cref="Guid"/>, a date, a record, a
/// <see cref="ulong"/>) goes in its JSON form, which is what the envelope and the transactional outbox carry too, so a
/// direct publish and a relayed one work with the same headers. The JSON form becomes AMQP values: an object is a table,
/// an array is a list, and a number is the narrowest of <see cref="int"/>, <see cref="long"/> and <see cref="double"/>
/// that represents it, as in <see cref="Abstractions.Consumers.IMessageContext.Headers"/>. The values inside a
/// dictionary or a list follow the same rules.
/// </summary>
internal static class AmqpFieldValue
{
    public static object? From(object? value, JsonSerializerOptions jsonOptions) => value switch
    {
        null or string or bool or byte or sbyte or short or ushort or int or uint or long or float or double => value,
        byte[] or AmqpTimestamp or BinaryTableValue => value,
        decimal number when FitsAmqpDecimal(number) => value,
        JsonElement element => FromJson(element),
        IDictionary dictionary => ToTable(dictionary, jsonOptions),
        IList list => list.Cast<object?>().Select(item => From(item, jsonOptions)).ToList(),
        _ => FromJson(JsonSerializer.SerializeToElement(value, jsonOptions)),
    };

    /// <summary>
    /// An AMQP decimal has 31 bits for its digits and one bit for its sign. When a <see cref="decimal"/> needs more, the
    /// client throws or, depending on its version, writes another number without an error.
    /// </summary>
    private static bool FitsAmqpDecimal(decimal value) => decimal.GetBits(value) is [>= 0, 0, 0, _];

    private static Dictionary<string, object?> ToTable(IDictionary dictionary, JsonSerializerOptions jsonOptions)
    {
        var table = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            table[entry.Key.ToString()!] = From(entry.Value, jsonOptions);
        }

        return table;
    }

    private static object? FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => FromJsonObject(element),
        JsonValueKind.Array => element.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt32(out var intValue) => intValue,
        JsonValueKind.Number when element.TryGetInt64(out var longValue) => longValue,
        JsonValueKind.Number => element.GetDouble(),
        _ => null,
    };

    private static Dictionary<string, object?> FromJsonObject(JsonElement element)
    {
        var table = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            // A JSON object from another producer can repeat a name, and the last one counts, as in JsonElement.GetProperty.
            table[property.Name] = FromJson(property.Value);
        }

        return table;
    }
}
