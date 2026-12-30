namespace Vulthil.SharedKernel.Http.Generator;

// Completes the records with cases. This needs every record of the client: a case can have a property with the type of its
// base record, so each of the two can come first.
internal sealed class CaseCompleter(Action<string, string> reportUntyped)
{
    public void Complete(RecordModel record)
    {
        var cases = record.Cases.Select(static known => known.Record).Where(derived => derived != record).ToList();
        foreach (var derived in cases)
        {
            derived.IsList = derived is { HasAdditionalProperties: false, Properties: [{ JsonName: "$values", Type.Item: not null }] };
        }

        AddPropertiesOfPlainCases(record, cases);
        foreach (var known in cases.Where(static derived => !derived.IsList).Append(record).Where(_ => cases.Count > 0))
        {
            ReportReservedNames(known);
        }
    }

    private void AddPropertiesOfPlainCases(RecordModel record, List<RecordModel> cases)
    {
        var definitions = record.PlainCases
            .SelectMany(static properties => properties)
            .GroupBy(static property => property.JsonName, StringComparer.Ordinal)
            .Where(sameName => FindProperty(record, sameName.Key) is null)
            .ToList();
        foreach (var sameName in definitions)
        {
            AddProperty(record, cases, [.. sameName]);
        }
    }

    // The property is required only when the JSON of every case has the member, because each case inherits it.
    private void AddProperty(RecordModel record, List<RecordModel> cases, List<PropertyModel> definitions)
    {
        var first = definitions[0];
        var type = first.Type;
        if (!definitions.TrueForAll(first.HasTypeOf))
        {
            type = TypeCatalog.AnyJson;
            reportUntyped(record.Name + Identifiers.ToPascalCase(first.JsonName), $"the cases without a '{record.Discriminator}' have different types for it");
        }

        var isInEveryCase = type == first.Type
            && definitions.Count == record.PlainCases.Count
            && definitions.TrueForAll(static definition => definition.IsRequired)
            && cases.TrueForAll(derived => FindProperty(derived, first.JsonName) is { } own ? own.IsRequired && own.HasTypeOf(first) : derived.IncludesBase);
        var allowsNull = !isInEveryCase || definitions.Exists(static definition => definition.Type.IsNullable) || cases.Exists(derived => FindProperty(derived, first.JsonName)?.Type.IsNullable == true);
        var property = first with
        {
            Type = allowsNull ? type.AsNullable() : type,
            IsRequired = isInEveryCase || definitions.Exists(static definition => definition.WritesNull),
        };
        record.Properties.Add(property);
        if (isInEveryCase)
        {
            return;
        }

        foreach (var derived in cases.Where(static derived => !derived.IsList))
        {
            Redefine(derived, property, isRequiredInBase: first.IsMandatory);
        }
    }

    // Gives a case its own definition of a property of the base record, when the one of the base record does not fit its JSON.
    private static void Redefine(RecordModel derived, PropertyModel inherited, bool isRequiredInBase)
    {
        var own = FindProperty(derived, inherited.JsonName);
        if (own is null)
        {
            if (inherited.WritesNull && !derived.IncludesBase)
            {
                derived.Properties.Add(inherited with { IsRequired = false, Redefines = true });
            }

            return;
        }

        var definition = own;
        if (own.Type.Name == inherited.Type.Name || inherited.Type.Name != TypeCatalog.AnyJson.Name && own.HasTypeOf(inherited))
        {
            definition = own.IsMandatory && isRequiredInBase
                ? own with { Type = inherited.Type with { IsNullable = false } }
                : own with { Type = inherited.Type, IsRequired = own.WritesNull };
            if (!definition.IsMandatory && definition.WritesNull == inherited.WritesNull)
            {
                return;
            }
        }

        derived.Properties[derived.Properties.IndexOf(own)] = definition with { Redefines = true };
    }

    private void ReportReservedNames(RecordModel record)
    {
        foreach (var property in record.Properties.Where(static property => property.JsonName.StartsWith("$", StringComparison.Ordinal)))
        {
            reportUntyped(record.Name, $"System.Text.Json cannot read its member '{property.JsonName}': in a type with cases, it keeps the names that start with '$' for itself");
        }
    }

    private static PropertyModel? FindProperty(RecordModel record, string jsonName) => record.Properties.Find(property => property.JsonName == jsonName);
}
