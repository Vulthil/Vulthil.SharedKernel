namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// A record of the client, for a schema with properties.
/// </summary>
internal sealed class RecordModel(string name, string? description)
{
    public string Name { get; } = name;

    public string? Description { get; } = description;

    public RecordModel? Base { get; private set; }

    public List<PropertyModel> Properties { get; } = [];

    /// <summary>
    /// The member of the JSON that says which record it is, when other records derive from this one.
    /// </summary>
    public string? Discriminator { get; set; }

    /// <summary>
    /// The records that derive from this one and have a value of the discriminator.
    /// </summary>
    public List<CaseModel> Cases { get; } = [];

    // The properties of each case without a value of the discriminator. The JSON of such a case is a value of this record.
    public List<IReadOnlyList<PropertyModel>> PlainCases { get; } = [];

    // The schema of the record contains the one of its base record, so the JSON has the members of the base record too.
    public bool IncludesBase { get; set; }

    // The record is a list. Its only property has the values.
    public bool IsList { get; set; }

    /// <summary>
    /// The JSON can have more members than the schema lists.
    /// </summary>
    public bool HasAdditionalProperties { get; set; }

    /// <summary>
    /// Returns the base record, its base record, and so on.
    /// </summary>
    public IEnumerable<RecordModel> Ancestors()
    {
        for (var ancestor = Base; ancestor is not null; ancestor = ancestor.Base)
        {
            yield return ancestor;
        }
    }

    /// <summary>
    /// Makes the record derive from another one. A record keeps its first base, and two records cannot derive from each
    /// other.
    /// </summary>
    public void DeriveFrom(RecordModel other)
    {
        if (Base is null && other != this && !other.Ancestors().Contains(this))
        {
            Base = other;
        }
    }
}
