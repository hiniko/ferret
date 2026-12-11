using System.Text.Json.Serialization;
using Ferret.Abstractions.Attributes;

namespace Ferret.Abstractions.Models;

/// <summary>
/// Service-layer query parameters used by the engine and SQL builders. Carries
/// pagination mode, search, sort, and filter parameters. Constructed by the
/// API-layer query DTOs (<c>OffsetApiQuery</c>, <c>CursorApiQuery</c>) and consumed
/// by <c>IQueryEngine.SearchOffsetAsync</c> / <c>SearchCursorAsync</c>.
/// </summary>
public sealed record PagedQuery<T, TKey>
    where T : class
    where TKey : notnull
{
    /// <summary>Which pagination shape this query uses. The engine dispatches on it.</summary>
    public PaginationMode Mode { get; init; } = PaginationMode.Offset;

    /// <summary>Maximum rows in the result page. Default 25.</summary>
    public int Limit { get; init; } = 25;

    /// <summary>Search term. Routed to one or more configured backends.</summary>
    public string? Search { get; init; }

    public IReadOnlyList<string> SearchFields { get; init; } = [];

    /// <summary>
    /// Result order, applied in sequence with the key as the final tiebreaker. Fields must be
    /// <c>[Sortable]</c>. With <see cref="Search"/> set, an explicit sort wins over rank (rank
    /// becomes the tiebreaker before the key); empty means rank order. Trigram and full-text
    /// sort every match. Vector and hybrid have no match threshold, so they sort a fixed window
    /// of the most relevant rows (<c>FerretOptions.WithSortedSearchCandidateLimit</c>, default
    /// 1000): <c>TotalCount</c> is the window size and pages past it are empty.
    /// </summary>
    public IReadOnlyList<SortClause> Sort { get; init; } = [];
    public IReadOnlyList<FilterClause> Filter { get; init; } = [];

    /// <summary>
    /// Server-enforced filters. Applied on top of <see cref="Filter"/> and authoritative: any
    /// clause in <see cref="Filter"/> targeting the same field is REPLACED, not combined. Use for
    /// restrictions a caller must not be able to widen or escape — tenant scoping, soft-delete,
    /// permission boundaries — so a hostile <c>?filter=TenantId:eq:other</c> cannot take effect.
    /// <para>
    /// Trusted server clauses: like base filters they skip the <c>[Filterable]</c> check and the
    /// per-property operator restriction, so they may target any mapped property. Set them in
    /// server code only and never copy caller input into them: a caller-chosen clause here could
    /// probe columns <c>[Filterable]</c> keeps private. JSON never sets this
    /// (<see cref="JsonIgnoreAttribute"/>), so a query bound from a request body cannot inject one.
    /// </para>
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<FilterClause> AuthoritativeFilter { get; init; } = [];

    /// <summary>
    /// Opaque cursor token consumed when <see cref="Mode"/> is <see cref="PaginationMode.Cursor"/>.
    /// Null on the first cursor-mode request and in offset mode.
    /// </summary>
    public string? Cursor { get; init; }

    /// <summary>
    /// Direction the cursor is consumed. <see cref="CursorDirection.None"/> indicates the
    /// caller did not supply a cursor (first cursor-mode request, or this is offset mode).
    /// </summary>
    public CursorDirection CursorDirection { get; init; } = CursorDirection.None;

    /// <summary>
    /// Page number in the app's <see cref="Configuration.PageNumbering"/> (default 1-based) for
    /// <see cref="PaginationMode.Offset"/>. Null means the first page. Ignored in cursor mode.
    /// </summary>
    public int? Page { get; init; }

    /// <summary>
    /// If true, the engine populates <c>TotalCount</c> on the offset result. Default false
    /// (callers requesting offset mode typically set this to true via the API binder).
    /// </summary>
    public bool RequestTotalCount { get; init; }

    /// <summary>Force a single search backend for this query, bypassing hybrid fusion. Null = default routing.</summary>
    public SearchBackend? Backend { get; init; }

    /// <summary>
    /// Externally-computed candidate restriction for search mode: only rows whose key is in
    /// this list are ranked. Combined by intersection when <see cref="Filter"/> clauses are
    /// also present; an empty list short-circuits to an empty result. Ignored when
    /// <see cref="Search"/> is not set. For callers whose filtering cannot be expressed as
    /// <see cref="FilterClause"/> (e.g. ORM-composed predicates): materialise the filtered
    /// keys and pass them here.
    /// </summary>
    public IReadOnlyList<TKey>? CandidateKeys { get; init; }

    /// <summary>
    /// Base filters to switch off for this query, by ordinal name. Server code only; no Ferret
    /// binder sets this, and JSON never does (<see cref="JsonIgnoreAttribute"/>), so a query bound
    /// from a request body cannot bypass a base filter.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> DisabledBaseFilters { get; init; } = [];

    /// <summary>
    /// Maps a property name to the wire name the caller used, so a <see cref="FerretQueryException"/>
    /// the engine raises about a field reports <see cref="FerretQueryException.Field"/> as the wire name
    /// and keeps the CLR name in <see cref="FerretQueryException.PropertyName"/>. Set by the API-layer
    /// query DTOs; null for code-built queries, whose faults keep the property name. Never bound from JSON.
    /// </summary>
    [JsonIgnore]
    public Func<string, string>? WireFieldName { get; init; }
}
