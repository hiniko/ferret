namespace Ferret.Core.Engine;

/// <summary>Table, schema and column names for one entity, as an adapter's own model maps them.</summary>
public sealed record EntityNaming
{
    public required string Table { get; init; }
    public string? Schema { get; init; }
    public required IReadOnlyDictionary<string, string> ColumnByProperty { get; init; }

    /// <summary>Foreign-key column for each reference navigation that owns its FK (single-column FKs only),
    /// including shadow and differently named FKs that have no CLR property.</summary>
    public IReadOnlyDictionary<string, string>? ForeignKeyColumnByNavigation { get; init; }
}

/// <summary>
/// Supplies authoritative table/schema/column names at registry-build time (e.g. from an EF model).
/// Implementations may return entries for more types than asked, such as join-hop targets.
/// </summary>
public interface IEntityNamingSource
{
    IReadOnlyDictionary<Type, EntityNaming> GetNaming(IEnumerable<Type> entityTypes);
}
