using System.Globalization;
using System.Text;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Reads JSON. The generator has its own reader because the compiler loads a generator without its dependencies, and the
/// compiler in Visual Studio does not always bring the version of System.Text.Json that the generator would ask for.
/// </summary>
internal sealed class JsonReader
{
    // A stack overflow would stop the compiler, and in an IDE it would stop the IDE.
    private const int MaxDepth = 256;

    private readonly string _text;
    private int _position;
    private int _depth;

    private JsonReader(string text) => _text = text;

    /// <exception cref="FormatException">The text is not JSON.</exception>
    public static JsonNode Read(string text)
    {
        var reader = new JsonReader(text);
        reader.SkipWhiteSpace();
        var node = reader.ReadValue();
        reader.SkipWhiteSpace();

        return reader._position == text.Length ? node : throw reader.Unexpected();
    }

    private JsonNode ReadValue()
    {
        return Current() switch
        {
            '{' => ReadNested(ReadObject),
            '[' => ReadNested(ReadArray),
            '"' => JsonNode.CreateText(ReadString()),
            _ => ReadLiteral(),
        };
    }

    private JsonNode ReadNested(Func<JsonNode> read)
    {
        _depth++;
        if (_depth > MaxDepth)
        {
            throw Unexpected();
        }

        var node = read();
        _depth--;

        return node;
    }

    private JsonNode ReadObject()
    {
        var members = new List<KeyValuePair<string, JsonNode>>();
        ReadList('}', () =>
        {
            if (Current() != '"')
            {
                throw Unexpected();
            }

            var name = ReadString();
            SkipWhiteSpace();
            Take(':');
            SkipWhiteSpace();
            members.Add(new KeyValuePair<string, JsonNode>(name, ReadValue()));
        });

        return JsonNode.CreateObject(members);
    }

    private JsonNode ReadArray()
    {
        var items = new List<JsonNode>();
        ReadList(']', () => items.Add(ReadValue()));

        return JsonNode.CreateArray(items);
    }

    private void ReadList(char end, Action readItem)
    {
        _position++;
        SkipWhiteSpace();
        if (Current() == end)
        {
            _position++;
            return;
        }

        while (true)
        {
            readItem();
            SkipWhiteSpace();
            if (Current() == end)
            {
                _position++;
                return;
            }

            Take(',');
            SkipWhiteSpace();
        }
    }

    private string ReadString()
    {
        var value = new StringBuilder();
        for (_position++; Current() != '"'; _position++)
        {
            value.Append(Current() == '\\' ? ReadEscape() : Current());
        }

        _position++;

        return value.ToString();
    }

    private char ReadEscape()
    {
        _position++;
        switch (Current())
        {
            case 'n':
                return '\n';
            case 't':
                return '\t';
            case 'r':
                return '\r';
            case 'b':
                return '\b';
            case 'f':
                return '\f';
            case '"' or '\\' or '/':
                return Current();
            case 'u' when _position + 4 < _text.Length
                && ushort.TryParse(_text.Substring(_position + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var character):
                _position += 4;
                return (char)character;
            default:
                throw Unexpected();
        }
    }

    private JsonNode ReadLiteral()
    {
        var start = _position;
        while (_position < _text.Length && (char.IsLetterOrDigit(_text[_position]) || _text[_position] is '-' or '+' or '.'))
        {
            _position++;
        }

        var value = _text.Substring(start, _position - start);
        if (value is "true" or "false" or "null" || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return JsonNode.CreateLiteral(value);
        }

        _position = start;
        throw Unexpected();
    }

    private void Take(char expected)
    {
        if (Current() != expected)
        {
            throw Unexpected();
        }

        _position++;
    }

    private void SkipWhiteSpace()
    {
        while (_position < _text.Length && _text[_position] is ' ' or '\t' or '\r' or '\n')
        {
            _position++;
        }
    }

    private char Current() => _position < _text.Length ? _text[_position] : throw Unexpected();

    private FormatException Unexpected()
    {
        var line = _text.Take(_position).Count(static character => character == '\n') + 1;

        return new FormatException(_position < _text.Length
            ? $"the character '{_text[_position]}' on line {line} is not valid JSON"
            : "the JSON ends too early");
    }
}
