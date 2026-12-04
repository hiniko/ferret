namespace Ferret.EntityFrameworkCore;

/// <summary>How EF global query filters apply when Ferret hydrates matched rows.</summary>
public enum QueryFilterMode
{
    /// <summary>EF query filters apply to hydration, except those named in the query's <c>DisabledBaseFilters</c>.</summary>
    Respect = 0,

    /// <summary>EF query filters are ignored during hydration: Ferret's SQL (base filters) is the single source of truth.</summary>
    Ignore = 1,
}

/// <summary>Options for EF hydration. Reached through <c>FerretEntityFrameworkOptions.Hydration</c>.</summary>
public sealed class EfHydrationOptions
{
    /// <summary>Default <see cref="QueryFilterMode.Respect"/>.</summary>
    public QueryFilterMode QueryFilters { get; set; } = QueryFilterMode.Respect;

    // Once-per-container guard for the unmatched-filter warning; this instance is a container singleton.
    internal int Warned;
}
