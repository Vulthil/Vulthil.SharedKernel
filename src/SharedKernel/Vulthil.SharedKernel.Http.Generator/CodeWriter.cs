using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Writes lines of C# with the right indentation.
/// </summary>
internal sealed class CodeWriter
{
    // C# ends a comment at each of these characters, and the rest of the text would be code.
    private static readonly char[] _lineBreaks = ['\n', '\r', '\u0085', '\u2028', '\u2029'];

    private static readonly string _version = typeof(CodeWriter).Assembly.GetName().Version.ToString();

    private readonly StringBuilder _code = new();
    private int _indentation;

    public void Line(string text = "")
    {
        if (text.Length > 0)
        {
            _code.Append(' ', _indentation * 4).Append(text);
        }

        _code.Append('\n');
    }

    public void Block(Action writeContent)
    {
        Line("{");
        _indentation++;
        writeContent();
        _indentation--;
        Line("}");
    }

    /// <summary>
    /// Writes each item, with an empty line between two items.
    /// </summary>
    public void Separated<T>(IEnumerable<T> items, Action<T> writeItem)
    {
        var isFirst = true;
        foreach (var item in items)
        {
            if (!isFirst)
            {
                Line();
            }

            writeItem(item);
            isFirst = false;
        }
    }

    public void Summary(string text)
    {
        var lines = text.Split(_lineBreaks).Select(static line => line.Trim()).Where(static line => line.Length > 0)
            .Select(static line => line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));

        Line("/// <summary>");
        foreach (var line in lines)
        {
            Line($"/// {line}");
        }

        Line("/// </summary>");
    }

    public void GeneratedCodeAttribute() =>
        Line($"[global::System.CodeDom.Compiler.GeneratedCode(\"Vulthil.SharedKernel.Http\", \"{_version}\")]");

    /// <summary>
    /// Writes a text as a C# string literal.
    /// </summary>
    public static string Literal(string text) => SymbolDisplay.FormatLiteral(text, quote: true);

    public override string ToString() => _code.ToString();
}
