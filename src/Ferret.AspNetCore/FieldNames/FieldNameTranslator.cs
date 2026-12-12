using System.Collections.Concurrent;
using Ferret.Abstractions.Models;

namespace Ferret.AspNetCore.FieldNames;

/// <summary>
/// A <see cref="FerretQueryException"/> whose <see cref="FerretQueryException.Field"/> is already the
/// wire spelling the client sent. Error mapping must not run <c>ToWire</c> on it again.
/// </summary>
internal sealed class FerretWireFieldException(FerretFault fault) : FerretQueryException(fault);

internal static class FieldNameTranslator
{
    // ponytail: keyed by resolver instance; resolvers are singletons. A per-request resolver would grow this map.
    private static readonly ConcurrentDictionary<(Type Type, IFerretFieldNameResolver Names), IReadOnlyDictionary<string, string>> Maps = new();

    public static string ToProperty<T>(IFerretFieldNameResolver names, string wire, string parameter)
        => TryMap<T>(names, wire) ?? throw new FerretWireFieldException(
            new FerretFault(parameter, wire, FerretFaultKind.UnknownField, null, $"unknown {parameter} field"));

    public static string? TryMap<T>(IFerretFieldNameResolver names, string wire)
        => Maps.GetOrAdd((typeof(T), names), static k =>
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in k.Type.GetProperties())
                if (p.GetIndexParameters().Length == 0) map.TryAdd(k.Names.ToWire(p.Name), p.Name); // first wins
            return map;
        }).GetValueOrDefault(wire);

    // Request parameter names (q, page, ...) are already wire spellings; only field names are mapped.
    public static Func<string, string> WireName(IFerretFieldNameResolver names)
        => property => FerretProblems.IsParameter(property) ? property : names.ToWire(property);

    public static IReadOnlyList<FilterClause> Filters<T>(IFerretFieldNameResolver names, IReadOnlyList<FilterClause> clauses)
        => clauses.Select(c => c with { Field = ToProperty<T>(names, c.Field, "filter") }).ToArray();

    public static IReadOnlyList<SortClause> Sorts<T>(IFerretFieldNameResolver names, IReadOnlyList<SortClause> clauses)
        => clauses.Select(c => c with { Field = ToProperty<T>(names, c.Field, "sort") }).ToArray();

    public static IReadOnlyList<string> SearchFields<T>(IFerretFieldNameResolver names, IReadOnlyList<string> fields)
        => fields.Select(f => TryMap<T>(names, f) ?? f).ToArray();
}
