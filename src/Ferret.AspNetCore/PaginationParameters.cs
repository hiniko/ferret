using Ferret.AspNetCore.Binding;
using Ferret.AspNetCore.FieldNames;
using Microsoft.AspNetCore.Mvc;

namespace Ferret.AspNetCore;

public abstract record PaginationParameters
{
    [ModelBinder(Name = "limit")]
    public int? Limit { get; init; }

    [ModelBinder(Name = "q")]
    public string? Q { get; init; }

    [ModelBinder(Name = "fields", BinderType = typeof(StringListBinder))]
    public IReadOnlyList<string> Fields { get; init; } = [];

    [ModelBinder(Name = "sort", BinderType = typeof(SortClauseListBinder))]
    public IReadOnlyList<SortClause> Sort { get; init; } = [];

    [ModelBinder(Name = "filter", BinderType = typeof(FilterClauseListBinder))]
    public IReadOnlyList<FilterClause> Filter { get; init; } = [];

    /// <summary>Maps wire field names to CLR properties in <c>ToPagedQuery</c>; set by the binders.</summary>
    internal IFerretFieldNameResolver FieldNames { get; init; } = FerretFieldNames.Identity;
}
