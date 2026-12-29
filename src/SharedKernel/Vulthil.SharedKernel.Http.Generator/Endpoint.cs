namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// One operation of the document.
/// </summary>
internal sealed record Endpoint(string Verb, string Path, JsonNode Operation, JsonNode PathItem)
{
    /// <summary>
    /// Returns the path in parts. A part is the name of a parameter, or a text that is always the same.
    /// </summary>
    public IEnumerable<(string Text, bool IsParameter)> PathParts()
    {
        var position = 0;
        while (position < Path.Length)
        {
            var start = Path.IndexOf('{', position);
            var end = start < 0 ? -1 : Path.IndexOf('}', start);
            if (end < 0)
            {
                yield return (Path.Substring(position), IsParameter: false);
                yield break;
            }

            yield return (Path.Substring(position, start - position), IsParameter: false);
            yield return (Path.Substring(start + 1, end - start - 1), IsParameter: true);
            position = end + 1;
        }
    }

    public override string ToString() => $"{Verb.ToUpperInvariant()} {Path}";
}
