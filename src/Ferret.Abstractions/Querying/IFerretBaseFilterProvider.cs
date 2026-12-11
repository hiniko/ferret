using Ferret.Abstractions.Models;

namespace Ferret.Abstractions.Querying;

/// <summary>
/// Supplies base filters for an entity type: static rules such as soft-delete or archived.
/// Registered as a singleton and called per query. Per-request rules such as tenant scoping belong
/// in <c>PagedQuery.AuthoritativeFilter</c> or Postgres row-level security, not here: cursor
/// fingerprints hash a base filter's fields, operators and values, so a value that changes per
/// request (for example a "now" cutoff) invalidates outstanding cursors.
/// </summary>
public interface IFerretBaseFilterProvider
{
    IEnumerable<BaseFilter> GetBaseFilters(Type entityType);
}
