namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// One value of the OpenAPI document. Two nodes are equal only when they are the same place in the document.
/// </summary>
internal sealed class JsonNode
{
    private readonly Dictionary<string, JsonNode> _members = new(StringComparer.Ordinal);

    private JsonNode(JsonNodeKind kind, string value = "")
    {
        Kind = kind;
        Value = value;
    }

    public JsonNodeKind Kind { get; }

    /// <summary>
    /// The text of a string, or the characters of a number, <c>true</c>, <c>false</c> or <c>null</c>.
    /// </summary>
    public string Value { get; }

    public IReadOnlyList<JsonNode> Items { get; private init; } = [];

    /// <summary>
    /// The names of the members of an object, in the order of the document.
    /// </summary>
    public IReadOnlyList<string> Names { get; private init; } = [];

    public bool IsTrue => Kind == JsonNodeKind.Literal && Value == "true";

    public JsonNode? this[string name] => _members.TryGetValue(name, out var member) ? member : null;

    public bool HasContentOf(JsonNode other) =>
        this == other
        || Kind == other.Kind
            && Value == other.Value
            && Items.Count == other.Items.Count
            && Items.Zip(other.Items, static (item, otherItem) => item.HasContentOf(otherItem)).All(static isSame => isSame)
            && Names.Count == other.Names.Count
            && Names.All(name => other[name] is { } member && this[name]!.HasContentOf(member));

    public static JsonNode CreateText(string value) => new(JsonNodeKind.Text, value);

    public static JsonNode CreateLiteral(string value) => new(JsonNodeKind.Literal, value);

    public static JsonNode CreateArray(IReadOnlyList<JsonNode> items) => new(JsonNodeKind.Array) { Items = items };

    public static JsonNode CreateObject(IReadOnlyList<KeyValuePair<string, JsonNode>> members)
    {
        var node = new JsonNode(JsonNodeKind.Object) { Names = [.. members.Select(static member => member.Key).Distinct(StringComparer.Ordinal)] };
        foreach (var member in members)
        {
            node._members[member.Key] = member.Value;
        }

        return node;
    }
}
