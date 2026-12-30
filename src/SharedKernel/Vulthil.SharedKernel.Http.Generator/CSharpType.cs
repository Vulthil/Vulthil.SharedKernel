namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// The C# type of a schema.
/// </summary>
internal sealed record CSharpType(string Name, CSharpTypeShape Shape, bool IsNullable = false)
{
    // The type of the items, when the type is a list.
    public CSharpType? Item { get; init; }

    public CSharpType AsNullable() => this with { IsNullable = true };

    public override string ToString() => IsNullable ? Name + "?" : Name;
}
