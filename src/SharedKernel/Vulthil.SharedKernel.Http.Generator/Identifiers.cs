using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Turns the names of the document into C# names, and keeps the names of one scope apart.
/// </summary>
/// <param name="reserved">The names that the scope cannot use.</param>
internal sealed class Identifiers(params IEnumerable<string> reserved)
{
    private readonly HashSet<string> _used = new(reserved, StringComparer.Ordinal);

    /// <summary>
    /// Returns the name, or the name with a number when the scope already has it.
    /// </summary>
    public string Add(string name)
    {
        var unique = name;
        var number = 1;
        while (!_used.Add(unique))
        {
            number++;
            unique = name + number;
        }

        return unique;
    }

    public static string ToPascalCase(string name)
    {
        var identifier = new StringBuilder();
        var isStartOfWord = true;
        foreach (var character in name)
        {
            if (char.IsLetterOrDigit(character))
            {
                identifier.Append(isStartOfWord ? char.ToUpperInvariant(character) : character);
            }

            isStartOfWord = !char.IsLetterOrDigit(character);
        }

        return identifier.Length == 0 || char.IsDigit(identifier[0]) ? "_" + identifier : identifier.ToString();
    }

    public static string ToCamelCase(string name)
    {
        var identifier = ToPascalCase(name);

        return char.ToLowerInvariant(identifier[0]) + identifier.Substring(1);
    }

    /// <summary>
    /// Writes a name that can be a keyword of C#. A word such as <c>required</c> is a keyword only in some places, but it
    /// cannot be the name of a type.
    /// </summary>
    public static string Escape(string identifier) =>
        SyntaxFacts.GetKeywordKind(identifier) == SyntaxKind.None && SyntaxFacts.GetContextualKeywordKind(identifier) == SyntaxKind.None
            ? identifier
            : "@" + identifier;
}
