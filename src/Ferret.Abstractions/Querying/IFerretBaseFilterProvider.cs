using Ferret.Abstractions.Models;

namespace Ferret.Abstractions.Querying;

/// <summary>
/// Supplies base filters for an entity type: static rules such as soft-delete or archived.
/// Registered as a singleton and called per query. Per-request rules such as tenant scoping belong
/// in <c>PagedQuery.AuthoritativeFilter</c> or Postgres row-level security, not here: cursor
/// fingerprints hash a base filter's fields and operators, not its values, so a cursor does not
/// notice a value that changes between requests.
/// </summary>
public interface IFerretBaseFilterProvider
{
    IEnumerable<BaseFilter> GetBaseFilters(Type entityType);
}
