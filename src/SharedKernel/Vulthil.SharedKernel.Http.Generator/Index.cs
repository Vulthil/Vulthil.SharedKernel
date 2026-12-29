namespace System;

/// <summary>
/// The compiler needs this type for a list pattern, and netstandard2.0 does not have it.
/// </summary>
internal readonly struct Index(int value, bool fromEnd)
{
    public int GetOffset(int length) => fromEnd ? length - value : value;
}
