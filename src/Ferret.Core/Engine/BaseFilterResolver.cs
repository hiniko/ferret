using System.Collections.Concurrent;
using System.Reflection;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Abstractions.Querying;
using Ferret.Core.Configuration;

namespace Ferret.Core.Engine;

/// <summary>Collects base filters for an entity from every provider, minus disabled names.</summary>
public sealed class BaseFilterResolver(IEnumerable<IFerretBaseFilterProvider> providers, BaseFilterOptions options)
{
    private readonly IFerretBaseFilterProvider[] _providers = providers.ToArray();

    public IReadOnlyList<BaseFilter> Resolve(Type entityType, IReadOnlyCollection<string>? disabledForQuery = null)
    {
        var byName = new Dictionary<string, List<FilterClause>>(StringComparer.Ordinal);
        foreach (var f in _providers.SelectMany(p => p.GetBaseFilters(entityType)))
        {
            if (options.Disabled.Contains(f.Name) || disabledForQuery?.Contains(f.Name) == true) continue;
            if (!byName.TryGetValue(f.Name, out var list)) byName[f.Name] = list = [];
            foreach (var c in f.Clauses) if (!list.Contains(c)) list.Add(c); // record equality dedupes attribute+convention
        }
        return [.. byName.Select(kv => new BaseFilter(kv.Key, kv.Value))];
    }
}

internal sealed class AttributeBaseFilterProvider : IFerretBaseFilterProvider
{
    private static readonly ConcurrentDictionary<Type, BaseFilter[]> Cache = new();

    public IEnumerable<BaseFilter> GetBaseFilters(Type entityType) =>
        Cache.GetOrAdd(entityType, static t =>
            [.. t.GetCustomAttributes<BaseFilterAttribute>(inherit: false)
                .GroupBy(a => a.Name, StringComparer.Ordinal)
                .Select(g => new BaseFilter(g.Key,
                    [.. g.Select(a => new FilterClause { Field = a.Property, Operator = a.Operator, Value = a.Value })]))]);
}

internal sealed class SoftDeleteConventionProvider(BaseFilterOptions options) : IFerretBaseFilterProvider
{
    // Instance cache: options are per container.
    private readonly ConcurrentDictionary<Type, BaseFilter[]> _cache = new();

    public IEnumerable<BaseFilter> GetBaseFilters(Type entityType) =>
        _cache.GetOrAdd(entityType, t =>
        {
            if (options.SoftDeleteConvention is not var (property, kind, name)) return [];
            if (t.GetProperty(property, BindingFlags.Public | BindingFlags.Instance) is null) return [];
            return [new BaseFilter(name,
                [kind == SoftDeleteKind.NullTimestamp ? Filters.IsNull(property) : Filters.Eq(property, false)])];
        });
}
