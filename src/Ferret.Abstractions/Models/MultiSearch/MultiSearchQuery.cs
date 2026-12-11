using System.Linq.Expressions;
using System.Text.Json.Serialization;

namespace Ferret.Abstractions.Models;

/// <summary>One entity's participation in a multisearch: what to search and how to shape hits.</summary>
public sealed class MultiSearchEntityDefinition
{
    public required Type EntityType { get; init; }

    /// <summary>An <c>Expression&lt;Func&lt;TEntity, TEntity&gt;&gt;</c> whose body is a new-expression or
    /// member-init over plain entity property accesses and constants; only the projected members
    /// are populated on the resulting hits.</summary>
    public required LambdaExpression Projection { get; init; }

    /// <summary>
    /// Trusted server clauses for this entity's arm: like base filters they skip the
    /// <c>[Filterable]</c> check and the per-property operator restriction, so they may target any
    /// mapped property. Set them in server code only and never copy caller input into them. JSON
    /// never sets this (<see cref="JsonIgnoreAttribute"/>).
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<FilterClause> Filters { get; init; } = [];
}

/// <summary>A validated multisearch request. Build via <see cref="MultiSearchQueryBuilder"/>.</summary>
public sealed class MultiSearchQuery
{
    public required string Search { get; init; }

    /// <summary>Top-k cap applied per entity group, not overall.</summary>
    public int PerEntityLimit { get; init; } = 5;

    public required IReadOnlyList<MultiSearchEntityDefinition> Entities { get; init; }

    /// <summary>Optional subset filter over <see cref="Entities"/>, matched case-insensitively against
    /// the engine-side entity name (the table name). Null or empty means all. The engine validates the
    /// names — the registry that knows them is not visible at this layer.</summary>
    public IReadOnlyList<string>? Types { get; init; }

    /// <summary>
    /// Base filters to switch off for this query, by ordinal name. Server code only; no Ferret
    /// binder sets this, and JSON never does (<see cref="JsonIgnoreAttribute"/>), so a query bound
    /// from a request body cannot bypass a base filter.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> DisabledBaseFilters { get; init; } = [];
}

/// <summary>Per-entity options within a multisearch registration.</summary>
public sealed class MultiSearchEntityOptions
{
    private readonly List<FilterClause> _filters = [];

    public IReadOnlyList<FilterClause> Filters => _filters;

    /// <summary>
    /// Adds a trusted server clause for this entity: like base filters it skips the
    /// <c>[Filterable]</c> check and the per-property operator restriction, so it may target any
    /// mapped property. Never copy caller input into it.
    /// </summary>
    public MultiSearchEntityOptions Filter(FilterClause clause)
    {
        ArgumentNullException.ThrowIfNull(clause);
        _filters.Add(clause);
        return this;
    }
}
