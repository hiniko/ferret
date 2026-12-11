namespace Ferret.Core.Backends.Hybrid;

internal sealed record RankedCandidateRequest
{
    public required string SourceTable { get; init; }
    public string? SidecarSchema { get; init; }
    public required IReadOnlyList<string> KeyColumns { get; init; }
    public required string SearchTerm { get; init; }
    public required int Depth { get; init; }
    public double? ConfidenceThreshold { get; init; }
    public required string CteName { get; init; }
    public string? QueryVectorParameterName { get; init; }

    /// <summary>
    /// Source scope for side-table backends: a parameterised predicate aliased against the
    /// source table as <c>e</c> (params <c>@f{n}</c>), or <c>TRUE</c> for an unfiltered scope.
    /// Null means unscoped. Vector restricts the KNN through
    /// <see cref="QuotedSourceTable"/>; full-text takes it via its own context.
    /// </summary>
    public string? ScopePredicateSql { get; init; }

    /// <summary>Source table, already quoted and schema-qualified. Required with <see cref="ScopePredicateSql"/>.</summary>
    public string? QuotedSourceTable { get; init; }
}
