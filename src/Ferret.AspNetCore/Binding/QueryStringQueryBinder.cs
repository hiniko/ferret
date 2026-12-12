using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Ferret.AspNetCore.Binding;

internal static class QueryStringQueryBinder
{
    public static OffsetApiQuery BindOffset(IQueryCollection query, IFerretFieldNameResolver names)
    {
        ArgumentNullException.ThrowIfNull(query);

        return new OffsetApiQuery
        {
            FieldNames = names,
            Q = String(query, "q"),
            Fields = StringList(query, "fields"),
            Limit = Int(query, "limit"),
            Sort = ClauseParsing.ParseSorts(Values(query, "sort")),
            Filter = ClauseParsing.ParseFilters(Values(query, "filter")),
            Page = Int(query, "page"),
            Count = Bool(query, "count") ?? false,
        };
    }

    public static CursorApiQuery BindCursor(IQueryCollection query, IFerretFieldNameResolver names)
    {
        ArgumentNullException.ThrowIfNull(query);

        return new CursorApiQuery
        {
            FieldNames = names,
            Q = String(query, "q"),
            Fields = StringList(query, "fields"),
            Limit = Int(query, "limit"),
            Sort = ClauseParsing.ParseSorts(Values(query, "sort")),
            Filter = ClauseParsing.ParseFilters(Values(query, "filter")),
            After = String(query, "after"),
            Before = String(query, "before"),
        };
    }

    public static MultiSearchApiQuery BindMultiSearch(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        return new MultiSearchApiQuery
        {
            Q = String(query, "q") ?? "",
            Types = SplitList(query["types"]),
            Limit = Int(query, "limit"),
        };
    }

    /// <summary>Splits plain name lists on commas; repeated keys still accumulate. Empty entries are dropped.</summary>
    internal static string[] SplitList(IEnumerable<string?> values)
        => values
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();

    // A scalar parameter may be given once: null when absent or empty, a 400 when repeated.
    private static string? Single(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var raw)) return null;
        if (raw.Count > 1)
            throw new FerretQueryException(new FerretFault(key, null, FerretFaultKind.RepeatedParameter, null, "may be given only once"));
        return string.IsNullOrEmpty(raw[0]) ? null : raw[0];
    }

    private static string? String(IQueryCollection query, string key) => Single(query, key);

    private static IReadOnlyList<string> StringList(IQueryCollection query, string key)
        => SplitList(query[key]);

    private static IEnumerable<string?> Values(IQueryCollection query, string key) => query[key];

    private static int? Int(IQueryCollection query, string key)
        => Single(query, key) is { } raw
            ? int.TryParse(raw, out var value)
                ? value
                : throw new FerretQueryException(new FerretFault(key, null, FerretFaultKind.InvalidValue, raw,
                    $"must be an integer; got '{raw}'"))
            : null;

    private static bool? Bool(IQueryCollection query, string key)
        => Single(query, key) is { } raw
            ? bool.TryParse(raw, out var value)
                ? value
                : throw new FerretQueryException(new FerretFault(key, null, FerretFaultKind.InvalidValue, raw,
                    $"must be true or false; got '{raw}'"))
            : null;
}
