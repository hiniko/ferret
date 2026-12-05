namespace Ferret.Abstractions.Hydration;

/// <summary>
/// Hydration request. SQL placeholders are positional <c>{0}</c>, <c>{1}</c>, …
/// matching the order of <c>Parameters</c>. Hydrators may translate to their native syntax.
/// </summary>
public sealed record HydrationRequest(string Sql, IReadOnlyList<object?> Parameters)
{
    /// <summary>
    /// Names of base filters bypassed for this query (the query's <c>DisabledBaseFilters</c>).
    /// An ORM hydrator that has a same-named query filter should skip it too.
    /// </summary>
    public IReadOnlyCollection<string> IgnoredQueryFilters { get; init; } = [];
}
