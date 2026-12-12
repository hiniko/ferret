namespace Ferret.Core.Engine;

/// <summary>
/// Supplies per-property nullability from an ORM model (e.g. EF Core). It overrides the
/// C# declaration when deciding whether a sort column may hold NULL.
/// </summary>
public interface IEntityNullabilitySource
{
    /// <summary>Maps property name to IsNullable for each entity; covers mapped CLR properties only.</summary>
    IReadOnlyDictionary<Type, IReadOnlyDictionary<string, bool>> GetNullability(IEnumerable<Type> entityTypes);
}
