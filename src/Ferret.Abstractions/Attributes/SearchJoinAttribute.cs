namespace Ferret.Abstractions.Attributes;

/// <summary>
/// Marks a collection navigation as a search join — children's <see cref="SearchableAttribute"/>
/// properties contribute to the parent's search ranking. Aggregate hop budget across a join chain
/// is capped at 5 for v1; engine throws at registration if the chain exceeds the budget.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class SearchJoinAttribute : Attribute
{
    /// <summary>Hops contributed by this navigation. Default 1.</summary>
    public int Depth { get; init; } = 1;

    /// <summary>Override the foreign-key column name (standalone mode only).</summary>
    public string? ForeignKey { get; init; }

    /// <summary>
    /// Raw SQL condition applied to the joined table in query-time search joins, e.g. to
    /// exclude soft-deleted or hidden children from parent ranking. Use the <c>{c}</c>
    /// placeholder for the joined table's alias:
    /// <c>Where = "{c}.deleted_at IS NULL AND {c}.hidden = false"</c>.
    /// Trusted developer metadata — never interpolate user input. Applied by query-time
    /// join backends (trigram); index-time backends (full-text sidecar) do not apply it.
    /// </summary>
    public string? Where { get; init; }

    /// <summary>
    /// How the full-text sidecar learns about writes to this joined table. Default
    /// <see cref="JoinSyncMode.Queued"/>: a trigger enqueues the owner into
    /// <c>ferret_reindex_jobs</c> and the <c>Ferret.Hosting</c> reindex worker refreshes it.
    /// <see cref="JoinSyncMode.Inline"/>: statement-level triggers on the joined table recompute
    /// the affected owners' sidecar rows in the writing transaction, so no worker is needed.
    /// Inline costs one owner re-aggregation per affected owner per statement on the joined
    /// table (write amplification). Inline is supported only on a one-hop join; a deeper chain
    /// that includes an inline join is rejected when the entity model is built.
    /// </summary>
    public JoinSyncMode Sync { get; init; } = JoinSyncMode.Queued;
}

/// <summary>How the full-text sidecar is kept fresh when a <see cref="SearchJoinAttribute"/> joined table changes.</summary>
public enum JoinSyncMode
{
    /// <summary>Writes enqueue a reindex job; the <c>Ferret.Hosting</c> worker refreshes the owner.</summary>
    Queued = 0,
    /// <summary>Triggers refresh the owner's sidecar row in the same transaction; no worker needed.</summary>
    Inline = 1,
}
