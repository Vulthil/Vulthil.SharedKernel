using System.Globalization;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Finds the C# type of each schema that an endpoint uses, and collects the records and the enums that the client needs.
/// </summary>
internal sealed class TypeCatalog
{
    // The type of a value that has no type of its own.
    public static readonly CSharpType AnyJson = Other("global::System.Text.Json.JsonElement");

    private readonly OpenApiDocument _document;
    private readonly DiscriminatorNames _discriminatorNames;
    private readonly Identifiers _typeNames;
    private readonly Action<string, string> _reportUntyped;
    private readonly Dictionary<JsonNode, string> _componentNames = [];
    private readonly Dictionary<JsonNode, CSharpType> _types = [];
    private readonly Dictionary<JsonNode, RecordModel> _records = [];
    private readonly HashSet<JsonNode> _schemasInProgress = [];
    private readonly HashSet<(JsonNode Schema, string Property)> _discriminators = [];
    private readonly List<EnumModel> _enums = [];

    /// <param name="document">The document.</param>
    /// <param name="typeNames">The names of all types in the client.</param>
    /// <param name="reportUntyped">Gets the name of a value that has no type of its own, and the reason.</param>
    public TypeCatalog(OpenApiDocument document, Identifiers typeNames, Action<string, string> reportUntyped)
    {
        _document = document;
        _discriminatorNames = new DiscriminatorNames(document);
        _typeNames = typeNames;
        _reportUntyped = reportUntyped;
        foreach (var name in document.Schemas?.Names ?? [])
        {
            _componentNames[document.Schemas![name]!] = typeNames.Add(Identifiers.ToPascalCase(name));
        }

        foreach (var schema in _componentNames.Keys.Where(IsBase))
        {
            foreach (var (_, target) in FindCases(schema))
            {
                IgnoreDiscriminator(target, _discriminatorNames.Find(schema)!);
            }
        }
    }

    public IEnumerable<RecordModel> Records => _records.Values;

    public IEnumerable<EnumModel> Enums => _enums;

    /// <summary>
    /// Returns the type of a schema.
    /// </summary>
    /// <param name="schema">The schema, or a reference to it.</param>
    /// <param name="name">The name for the type when the schema has no name in the document.</param>
    public CSharpType Find(JsonNode schema, string name)
    {
        if (_document.Follow(schema) is not { } target)
        {
            return Untyped(name, $"the document has no '{schema["$ref"]!.Value}'");
        }

        if (!_types.TryGetValue(target, out var type))
        {
            if (!_schemasInProgress.Add(target))
            {
                return Untyped(name, "the schema contains only itself");
            }

            type = Read(target, _componentNames.TryGetValue(target, out var componentName) ? componentName : name);
            _schemasInProgress.Remove(target);
            _types[target] = type;
        }

        return AllowsNull(target) || AllowsNull(schema) ? type.AsNullable() : type;
    }

    /// <summary>
    /// Leaves out the property that says which case a schema is. The reader of the JSON uses it, and the record does not
    /// need it.
    /// </summary>
    public void IgnoreDiscriminator(JsonNode schema, string discriminatorName) => _discriminators.Add((schema, discriminatorName));

    /// <summary>
    /// Returns the properties of a schema and of the schemas that it extends, without the ones of a base record.
    /// </summary>
    public IReadOnlyList<PropertyModel> PropertiesOf(JsonNode schema, string ownerName)
    {
        var parts = Parts(schema);
        var required = new HashSet<string>(parts.SelectMany(static part => part["required"]?.Items ?? []).Select(static item => item.Value), StringComparer.Ordinal);

        return [.. parts
            .Where(static part => part["properties"] is not null)
            .SelectMany(static part => part["properties"]!.Names.Select(name => (Name: name, Schema: part["properties"]![name]!)))
            .Where(property => !_discriminators.Contains((schema, property.Name)))
            .GroupBy(static property => property.Name, StringComparer.Ordinal)
            .Select(static properties => properties.Last())
            .Select(property => new PropertyModel(
                property.Name,
                property.Schema,
                Find(property.Schema, ownerName + Identifiers.ToPascalCase(property.Name)),
                required.Contains(property.Name),
                (property.Schema["description"] ?? _document.Follow(property.Schema)?["description"])?.Value))];
    }

    /// <summary>
    /// Returns the schema and the schemas that it extends with <c>allOf</c>. A schema that other records derive from is not
    /// a part, because it is the base record.
    /// </summary>
    public IReadOnlyList<JsonNode> Parts(JsonNode schema) => ReadExtended(schema).Parts;

    public bool HasAdditionalProperties(JsonNode schema) =>
        Parts(schema).Any(static part => part["additionalProperties"] is { Kind: JsonNodeKind.Object } or { IsTrue: true });

    private (IReadOnlyList<JsonNode> Parts, IReadOnlyList<JsonNode> Bases) ReadExtended(JsonNode schema)
    {
        var parts = new List<JsonNode>();
        var bases = new List<JsonNode>();
        var known = new HashSet<JsonNode>();
        Add(schema);

        return (parts, bases);

        void Add(JsonNode part)
        {
            if (_document.Follow(part) is not { } target || !known.Add(target))
            {
                return;
            }

            // The first one is the schema itself, and that can be a base record too.
            if (known.Count > 1 && IsBase(target))
            {
                bases.Add(target);
                return;
            }

            foreach (var extended in target["allOf"]?.Items ?? [])
            {
                Add(extended);
            }

            parts.Add(target);
        }
    }

    public static IReadOnlyList<JsonNode> Choices(JsonNode schema) => (schema["oneOf"] ?? schema["anyOf"])?.Items ?? [];

    private bool IsBase(JsonNode schema) => _discriminatorNames.Find(schema) is not null;

    private static bool AllowsNull(JsonNode schema) =>
        schema["nullable"]?.IsTrue == true
        || TypesOf(schema).Contains("null")
        || schema["enum"]?.Items.Any(IsNull) == true
        || Choices(schema).Any(static choice => TypesOf(choice) is ["null"]);

    private static bool IsNull(JsonNode node) => node is { Kind: JsonNodeKind.Literal, Value: "null" };

    private static string[] TypesOf(JsonNode schema) => schema["type"] switch
    {
        { Kind: JsonNodeKind.Array } types => [.. types.Items.Select(static type => type.Value)],
        { } type => [type.Value],
        null => [],
    };

    private static CSharpType Scalar(string name) => new(name, CSharpTypeShape.Scalar);

    private static CSharpType Other(string name) => new(name, CSharpTypeShape.Other);

    private CSharpType Untyped(string name, string reason)
    {
        _reportUntyped(name, reason);

        return AnyJson;
    }

    private CSharpType Read(JsonNode schema, string name)
    {
        if (IsBase(schema) || schema["properties"] is { Names.Count: > 0 })
        {
            return ReadRecord(schema, name);
        }

        if (schema["allOf"] is { Items: { Count: > 0 } extended })
        {
            // Many tools wrap one reference in allOf to give it a description or to allow null.
            var parts = extended.Where(static part => part.Names.Any(static member => member is not ("description" or "nullable" or "default"))).ToArray();

            return parts is [{ } single] && _document.Follow(single) is var target && (target is null || !IsBase(target)) ? Find(single, name) : ReadRecord(schema, name);
        }

        var choices = Choices(schema).Where(static choice => TypesOf(choice) is not ["null"]).ToArray();
        if (choices.Length > 0)
        {
            return choices is [var choice] ? Find(choice, name) : Untyped(name, "the schema is a choice without a discriminator");
        }

        if (schema["enum"] is { } values && values.Items.Where(static value => !IsNull(value)).ToList() is { Count: > 0 } items && items.All(static item => item.Kind == JsonNodeKind.Text))
        {
            return ReadEnum(schema, name, [.. items.Select(static item => item.Value)]);
        }

        return ReadByType(schema, name);
    }

    private CSharpType ReadByType(JsonNode schema, string name)
    {
        var types = TypesOf(schema).Where(static type => type != "null").ToArray();

        // A service that also reads numbers from a string says so with a second type and a pattern for the string.
        if (schema["pattern"] is not null && types.Any(static type => type is "integer" or "number"))
        {
            types = [.. types.Where(static type => type != "string")];
        }

        return types switch
        {
            [] => schema["const"] is { Kind: JsonNodeKind.Text } ? Scalar("string") : AnyJson,
            ["string"] => ReadText(schema, name),
            ["integer"] => Scalar(IntegerOf(schema["format"]?.Value)),
            ["number"] => Scalar(schema["format"]?.Value switch { "decimal" => "decimal", "float" => "float", _ => "double" }),
            ["boolean"] => Scalar("bool"),
            ["array"] => ReadList(schema, name),
            ["object"] => ReadMap(schema, name),
            _ => Untyped(name, "the schema has more than one type"),
        };
    }

    private static string IntegerOf(string? format) => format switch
    {
        "int32" => "int",
        "int16" => "short",
        "int8" => "sbyte",
        "uint8" => "byte",
        "uint16" => "ushort",
        "uint32" => "uint",
        "uint64" => "ulong",
        _ => "long",
    };

    private CSharpType ReadText(JsonNode schema, string name) => schema["format"]?.Value switch
    {
        "uuid" => Scalar("global::System.Guid"),
        "date-time" => Scalar("global::System.DateTimeOffset"),
        "date" => Scalar("global::System.DateOnly"),
        "time" => Scalar("global::System.TimeOnly"),
        "uri" => Scalar("global::System.Uri"),
        "byte" => Other("byte[]"),
        "binary" => Untyped(name, "the schema is a file"),
        _ => Scalar("string"),
    };

    private CSharpType ReadList(JsonNode schema, string name)
    {
        var item = schema["items"] is { Kind: JsonNodeKind.Object } items ? Find(items, name + "Item") : AnyJson;

        return new CSharpType(
            $"global::System.Collections.Generic.IReadOnlyList<{item}>",
            item.Shape == CSharpTypeShape.Scalar ? CSharpTypeShape.ScalarList : CSharpTypeShape.Other)
        {
            Item = item,
        };
    }

    private CSharpType ReadMap(JsonNode schema, string name)
    {
        var value = schema["additionalProperties"] is { Kind: JsonNodeKind.Object } values ? Find(values, name + "Value") : AnyJson;

        return Other($"global::System.Collections.Generic.IReadOnlyDictionary<string, {value}>");
    }

    private CSharpType ReadEnum(JsonNode schema, string name, IReadOnlyList<string> values)
    {
        var enumModel = new EnumModel(NameOf(schema, name), schema["description"]?.Value, values);
        _enums.Add(enumModel);

        return Scalar(enumModel.Name);
    }

    private CSharpType ReadRecord(JsonNode schema, string name)
    {
        var record = new RecordModel(NameOf(schema, name), schema["description"]?.Value);
        var type = Other(record.Name);

        // The type is known before its properties are, because a property can have the type of its own record.
        _records[schema] = record;
        _types[schema] = type;

        if (IsBase(schema) && FindCases(schema).Count > 0)
        {
            IgnoreDiscriminator(schema, _discriminatorNames.Find(schema)!);
        }

        var (parts, bases) = ReadExtended(schema);
        record.HasAdditionalProperties = HasAdditionalProperties(schema);
        record.Properties.AddRange(PropertiesOf(schema, record.Name));
        foreach (var baseSchema in bases)
        {
            Find(baseSchema, record.Name + "Base");
            record.DeriveFrom(_records[baseSchema]);
            record.IncludesBase |= record.Base == _records[baseSchema];
        }

        if (bases.Count > 1)
        {
            _reportUntyped(record.Name, $"it extends {bases.Count} base records, and a record can have only one");
        }

        if (IsBase(schema))
        {
            record.HasAdditionalProperties |= IsWithoutMembers(schema);
            ReadCases(schema, record);
        }
        else if (parts.SelectMany(Choices).Any(static choice => choice["$ref"] is not null || choice["properties"] is not null))
        {
            _reportUntyped(record.Name, "the schema is a choice without a discriminator, so the record has only the properties that every choice has");
        }

        return type;
    }

    /// <summary>
    /// A schema with a name has a type name already. The name of any other schema comes from the place where it is used.
    /// </summary>
    private string NameOf(JsonNode schema, string name) =>
        _componentNames.TryGetValue(schema, out var componentName) ? componentName : _typeNames.Add(name);

    private void ReadCases(JsonNode schema, RecordModel record)
    {
        record.Discriminator = _discriminatorNames.Find(schema)!;
        var cases = FindCases(schema);

        foreach (var choice in Choices(schema).Select(_document.Follow).Where(choice => choice is not null && TypesOf(choice) is not ["null"] && cases.TrueForAll(known => known.Target != choice)))
        {
            if (FindProperty(choice!, record.Discriminator) is not null)
            {
                _reportUntyped(record.Name, "one of its choices has no name in the document");
            }
            else if (TypesOf(choice!) is { Length: > 0 } types && !types.Contains("object"))
            {
                _reportUntyped(record.Name, $"one of its cases is not an object, so its JSON has no '{record.Discriminator}'");
            }
            else
            {
                // System.Text.Json writes such a case without the discriminator, and it reads this JSON as the base type.
                // ASP.NET Core also lists a base class that is not abstract like this.
                record.PlainCases.Add(PropertiesOf(choice!, record.Name));
                record.HasAdditionalProperties |= HasAdditionalProperties(choice!);
            }
        }

        foreach (var (value, target) in cases)
        {
            var name = record.Name + Identifiers.ToPascalCase(value);
            IgnoreDiscriminator(target, record.Discriminator);
            Find(target, name);
            if (!_records.TryGetValue(target, out var derived))
            {
                _reportUntyped(name, "a case of a choice must be an object");
                continue;
            }

            derived.DeriveFrom(record);
            if (derived != record && !derived.Ancestors().Contains(record))
            {
                _reportUntyped(name, derived.Base is { } otherBase
                    ? $"it is a case of '{otherBase.Name}' already, and a record can have only one base"
                    : $"'{record.Name}' derives from it");
            }
            else if (record.Cases.Find(known => known.Record == derived) is { } knownCase)
            {
                _reportUntyped(name, $"it is the same record as '{knownCase.Value}', and a record can have only one name in a choice");
            }
            else
            {
                record.Cases.Add(new CaseModel(value, IsNumber(value, FindProperty(target, record.Discriminator) ?? FindProperty(schema, record.Discriminator)), derived));
            }
        }
    }

    /// <summary>
    /// Finds the schemas that belong to a discriminator. For a schema that the mapping does not have, the value of the
    /// discriminator is the only one that the schema allows, or the name of the schema.
    /// </summary>
    private List<(string Value, JsonNode Target)> FindCases(JsonNode schema)
    {
        var discriminatorName = _discriminatorNames.Find(schema)!;
        var mapping = schema["discriminator"]?["mapping"];
        var usesSchemaNames = schema["discriminator"] is not null && mapping is null && !IsWithoutValues(schema, discriminatorName);
        var cases = new List<(string Value, JsonNode Target)>();
        foreach (var value in mapping?.Names ?? [])
        {
            if (_document.Follow(_document.Find(mapping![value]!.Value)) is { } target && (target != schema || !IsWithoutMembers(schema)))
            {
                cases.Add((value, target));
            }
        }

        var mapped = new HashSet<JsonNode>(cases.Select(static known => known.Target));
        var choices = new HashSet<JsonNode>(Choices(schema)
            .Select(_document.Follow)
            .Where(choice => choice is not null && (FindProperty(choice, discriminatorName) is not null || usesSchemaNames))!);

        cases.AddRange((_document.Schemas?.Names ?? [])
            .Select(name => (Value: name, Target: _document.Schemas![name]!))
            .Where(component => component.Target != schema
                && !mapped.Contains(component.Target)
                && (choices.Contains(component.Target)
                    || component.Target["allOf"]?.Items.Any(extended => _document.Follow(extended) == schema) == true))
            .Select(component => (DiscriminatorNames.FindFixedValue(FindProperty(component.Target, discriminatorName))?.Value ?? component.Value, component.Target)));

        return cases;
    }

    // ASP.NET Core leaves out all cases of a base schema when one of them allows every object. The JSON can then have any
    // member, and a value of the discriminator that refers to the base schema itself does not describe its case.
    private bool IsWithoutMembers(JsonNode schema) => Choices(schema).Count == 0 && Parts(schema).All(static part => part["properties"] is null);

    // Other tools can leave out the mapping and also the property, and the names of the schemas are then the values. ASP.NET
    // Core leaves out both of them only when no case has a value, and `$type` is the name that it uses.
    private bool IsWithoutValues(JsonNode schema, string discriminatorName) => discriminatorName == "$type" && FindProperty(schema, discriminatorName) is null;

    // The mapping has each value as a text, so only the schema of the discriminator says that the JSON has a number.
    private static bool IsNumber(string value, JsonNode? discriminator) =>
        discriminator is not null
        && int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
        && (discriminator["enum"]?.Items.Any(item => item.Kind == JsonNodeKind.Literal && item.Value == value) ?? TypesOf(discriminator).Contains("integer"));

    private JsonNode? FindProperty(JsonNode schema, string name) =>
        Parts(schema).Select(part => _document.Follow(part["properties"]?[name])).FirstOrDefault(static property => property is not null);
}
