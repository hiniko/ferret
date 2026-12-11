using Microsoft.AspNetCore.Mvc;

namespace Ferret.AspNetCore;

/// <summary>Bound multi-search request (<c>q</c>, <c>types</c>, <c>limit</c>). Bound in one step by
/// <c>AddFerretMvcBinding</c>, so the action parameter's name never matters.</summary>
public sealed record MultiSearchApiQuery
{
    [ModelBinder(Name = "q")]
    public string? Q { get; init; }

    [ModelBinder(Name = "types")]
    public IReadOnlyList<string> Types { get; init; } = [];

    [ModelBinder(Name = "limit")]
    public int? Limit { get; init; }
}
