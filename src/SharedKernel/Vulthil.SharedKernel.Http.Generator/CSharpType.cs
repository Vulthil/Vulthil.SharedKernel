namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// The C# type of a schema.
/// </summary>
internal sealed record CSharpType(string Name, CSharpTypeShape Shape, bool IsNullable = false)
{
    public CSharpType AsNullable() => this with { IsNullable = true };

    public override string ToString() => IsNullable ? Name + "?" : Name;
}
