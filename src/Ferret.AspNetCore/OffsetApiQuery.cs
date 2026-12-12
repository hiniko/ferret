using System.Globalization;
using Ferret.Abstractions;
using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Mvc;

namespace Ferret.AspNetCore;

public sealed record OffsetApiQuery : PaginationParameters
{
    [ModelBinder(Name = "page")]
    public int? Page { get; init; }

    [ModelBinder(Name = "count")]
    public bool Count { get; init; }

    public PagedQuery<T, TKey> ToPagedQuery<T, TKey>(PaginationDefaults defaults)
        where T : class where TKey : notnull
        => ToPagedQuery<T, TKey>(defaults, []);

    // authoritativeFilters: server-enforced clauses, applied on top of the caller's ?filter= and
    // authoritative — a caller clause on the same field is replaced, not combined, so a request
    // cannot widen or escape a tenant / soft-delete / permission boundary.
    public PagedQuery<T, TKey> ToPagedQuery<T, TKey>(
        PaginationDefaults defaults,
        IReadOnlyList<FilterClause> authoritativeFilters)
        where T : class where TKey : notnull
    {
        var limit = Limit ?? defaults.DefaultLimit;
        if (limit < 1)
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                limit.ToString(CultureInfo.InvariantCulture), "must be at least 1"));
        if (limit > defaults.MaxLimit)
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                limit.ToString(CultureInfo.InvariantCulture), $"exceeds maximum ({defaults.MaxLimit})"));
        return new PagedQuery<T, TKey>
        {
            Mode = PaginationMode.Offset,
            Limit = limit,
            Search = Q,
            SearchFields = FieldNameTranslator.SearchFields<T>(FieldNames, Fields),
            Sort = FieldNameTranslator.Sorts<T>(FieldNames, Sort),
            Filter = FieldNameTranslator.Filters<T>(FieldNames, Filter),
            WireFieldName = FieldNameTranslator.WireName(FieldNames),
            AuthoritativeFilter = authoritativeFilters,
            Page = Page,
            RequestTotalCount = Count,
        };
    }
}
