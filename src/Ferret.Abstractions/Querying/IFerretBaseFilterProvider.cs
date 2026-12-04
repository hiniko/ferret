using Ferret.Abstractions.Models;

namespace Ferret.Abstractions.Querying;

/// <summary>
/// Supplies base filters for an entity type. Registered as a singleton and called per query,
/// so it may read ambient state (e.g. the current tenant).
/// </summary>
public interface IFerretBaseFilterProvider
{
    IEnumerable<BaseFilter> GetBaseFilters(Type entityType);
}
