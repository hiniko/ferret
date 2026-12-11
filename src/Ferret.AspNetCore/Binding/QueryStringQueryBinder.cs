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

        int? limit = null;
        if (query.TryGetValue("limit", out var rawLimit) && rawLimit.Count > 0 && !string.IsNullOrEmpty(rawLimit[0]))
        {
            // Only the first value counts, as before.
            if (!int.TryParse(rawLimit[0], out var parsed))
            {
                throw new FerretQueryException("limit", $"must be a positive integer; got '{rawLimit[0]}'");
            }
            limit = parsed;
        }

        return new MultiSearchApiQuery
        {
            Q = query["q"].ToString(),
            Types = query["types"]
                .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToArray(),
            Limit = limit,
        };
    }

    private static string? String(IQueryCollection query, string key)
    {
        var value = query[key].ToString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static IReadOnlyList<string> StringList(IQueryCollection query, string key)
        => query[key].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToArray();

    private static IEnumerable<string?> Values(IQueryCollection query, string key) => query[key];

    // First value wins for a repeated key (matches multi-search); a present-but-unparseable value is a 400.
    private static int? Int(IQueryCollection query, string key)
    {
        if (!query.TryGetValue(key, out var raw) || raw.Count == 0 || string.IsNullOrEmpty(raw[0])) return null;
        return int.TryParse(raw[0], out var value)
            ? value
            : throw new FerretQueryException(key, $"must be an integer; got '{raw[0]}'");
    }

    private static bool? Bool(IQueryCollection query, string key)
        => bool.TryParse(query[key].ToString(), out var value) ? value : null;
}
