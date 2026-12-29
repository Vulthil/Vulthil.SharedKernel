namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Finds the endpoints and the references of an OpenAPI 3 document.
/// </summary>
internal sealed class OpenApiDocument
{
    private static readonly string[] _verbs = ["get", "put", "post", "delete", "options", "head", "patch", "trace", "query"];

    // A reference can point to a reference. No real document has a longer chain, and an endless one must stop.
    private const int MaxReferences = 32;

    private readonly JsonNode _root;

    private OpenApiDocument(JsonNode root) => _root = root;

    /// <summary>
    /// The schemas of the document that have a name.
    /// </summary>
    public JsonNode? Schemas => _root["components"]?["schemas"];

    /// <exception cref="FormatException">The text is not the JSON of an OpenAPI 3 document.</exception>
    public static OpenApiDocument Read(string text)
    {
        var root = JsonReader.Read(text);
        if (root["openapi"]?.Value.StartsWith("3.", StringComparison.Ordinal) != true)
        {
            throw new FormatException("it is not an OpenAPI 3 document");
        }

        return new OpenApiDocument(root);
    }

    public IEnumerable<Endpoint> Endpoints()
    {
        var paths = _root["paths"];
        foreach (var path in paths?.Names ?? [])
        {
            var pathItem = Follow(paths![path]!);
            foreach (var verb in _verbs)
            {
                if (pathItem?[verb] is { } operation)
                {
                    yield return new Endpoint(verb, path, operation, pathItem);
                }
            }
        }
    }

    /// <summary>
    /// Returns the node, or the node that it refers to.
    /// </summary>
    /// <returns><see langword="null"/> when the document does not have the node.</returns>
    public JsonNode? Follow(JsonNode? node)
    {
        for (var count = 0; count < MaxReferences; count++)
        {
            if (node?["$ref"] is not { Kind: JsonNodeKind.Text } reference)
            {
                return node;
            }

            node = Find(reference.Value);
        }

        return null;
    }

    /// <summary>
    /// Finds the target of a reference such as <c>#/components/schemas/Order</c>, or of the plain name of a schema, which
    /// a discriminator can use.
    /// </summary>
    public JsonNode? Find(string reference)
    {
        if (reference == "#")
        {
            return _root;
        }

        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return Schemas?[reference];
        }

        var node = _root;
        foreach (var step in reference.Substring(2).Split('/'))
        {
            var name = Uri.UnescapeDataString(step).Replace("~1", "/").Replace("~0", "~");
            var next = node.Kind == JsonNodeKind.Array && int.TryParse(name, out var index) ? node.Items.ElementAtOrDefault(index) : node[name];
            if (next is null)
            {
                return null;
            }

            node = next;
        }

        return node;
    }
}
