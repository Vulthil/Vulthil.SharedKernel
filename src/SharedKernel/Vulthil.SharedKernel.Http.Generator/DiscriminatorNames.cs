using System.Globalization;

namespace Vulthil.SharedKernel.Http.Generator;

// Finds the member of the JSON that says which case of a type a value is.
internal sealed class DiscriminatorNames
{
    private readonly OpenApiDocument _document;
    private readonly Dictionary<JsonNode, string> _undeclaredNames = [];

    public DiscriminatorNames(OpenApiDocument document)
    {
        _document = document;
        var componentNames = (document.Schemas?.Names ?? []).ToDictionary(name => document.Schemas![name]!);
        foreach (var schema in componentNames.Keys.Where(static schema => schema["discriminator"] is null))
        {
            if (FindUndeclaredName(schema, componentNames) is { } name)
            {
                _undeclaredNames[schema] = name;
            }
        }
    }

    public string? Find(JsonNode schema) =>
        schema["discriminator"]?["propertyName"]?.Value ?? (_undeclaredNames.TryGetValue(schema, out var name) ? name : null);

    // Returns the only value that a member can have, when System.Text.Json can use it for a case.
    public static JsonNode? FindFixedValue(JsonNode? member) =>
        member?["enum"]?.Items is [{ } value] && (value.Kind == JsonNodeKind.Text || value.Kind == JsonNodeKind.Literal && int.TryParse(value.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            ? value
            : null;

    // ASP.NET Core leaves the discriminator out when a value of the base type itself comes without it, and
    // Vulthil.SharedKernel.Api does so when the mapping has one place for two values. The schema of each case has its value
    // then. The name of such a schema starts with the name of the base type, and no other type uses that schema, so the
    // client does not need the member anywhere else.
    private string? FindUndeclaredName(JsonNode schema, Dictionary<JsonNode, string> componentNames)
    {
        var cases = TypeCatalog.Choices(schema).Select(_document.Follow).ToList();

        return cases.TrueForAll(IsCase)
            ? cases.SelectMany(static known => known!["properties"]?.Names ?? []).FirstOrDefault(name => IsDiscriminator(name, schema, cases!))
            : null;

        bool IsCase(JsonNode? target) =>
            target is not null
            && target != schema
            && componentNames.TryGetValue(target, out var name)
            && name.StartsWith(componentNames[schema], StringComparison.Ordinal);
    }

    private static bool IsDiscriminator(string name, JsonNode schema, List<JsonNode> cases)
    {
        var casesWithMember = cases.FindAll(known => known["properties"]?[name] is not null);
        var values = casesWithMember.ConvertAll(known => FindFixedValue(known["properties"]![name]));

        return values.TrueForAll(static value => value is not null)
            && values.Select(static value => (value!.Kind, value.Value)).Distinct().Count() == values.Count
            && casesWithMember.TrueForAll(known => IsRequired(name, known) || IsRequired(name, schema));
    }

    private static bool IsRequired(string name, JsonNode schema) => schema["required"]?.Items.Any(item => item.Value == name) == true;
}
