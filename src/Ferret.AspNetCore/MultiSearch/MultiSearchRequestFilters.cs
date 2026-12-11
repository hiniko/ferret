namespace Ferret.AspNetCore;

/// <summary>Per-request, server-supplied filters for <see cref="FerretMultiSearch"/>, ANDed after the
/// entity's static filters. Never built from the query string.</summary>
public sealed class MultiSearchRequestFilters
{
    private readonly Dictionary<Type, List<FilterClause>> _byType = [];

    internal IReadOnlyDictionary<Type, List<FilterClause>> ByType => _byType;

    public MultiSearchRequestFilters For<T>(params FilterClause[] clauses) where T : class
    {
        ArgumentNullException.ThrowIfNull(clauses);
        if (!_byType.TryGetValue(typeof(T), out var list))
        {
            _byType[typeof(T)] = list = [];
        }
        list.AddRange(clauses);
        return this;
    }
}
