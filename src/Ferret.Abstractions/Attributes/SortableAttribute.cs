namespace Ferret.Abstractions.Attributes;

/// <summary>Where NULLs sort for a nullable <see cref="SortableAttribute"/> column.</summary>
public enum Nulls
{
    /// <summary>Offset paging only; a cursor refuses a nullable column.</summary>
    Unspecified = 0,
    /// <summary>NULLs sort before every value, in either direction.</summary>
    First = 1,
    /// <summary>NULLs sort after every value, in either direction.</summary>
    Last = 2,
}

/// <summary>
/// Allowlists this property for sort clauses received from untrusted input.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class SortableAttribute : Attribute
{
    /// <summary>Declared NULL placement. Ignored on a non-null column.</summary>
    public Nulls Nulls { get; init; }
}
