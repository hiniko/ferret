namespace Ferret.Core.Configuration;

/// <summary>Resolved runtime knobs consumed by <c>FerretEngine</c>. Populated from <see cref="FerretOptions"/> at DI time.</summary>
public sealed class FerretRuntimeOptions
{
    public int SlowQueryThresholdMs { get; init; } = 500;
    public bool LogStatements { get; init; }

    /// <summary>Schema holding Ferret's own objects (reindex jobs, vector registry). Defaults to <c>public</c>.</summary>
    public string FerretSchema { get; init; } = "public";

    /// <summary>When full-text and vector search join the source table. Defaults to <see cref="SourceScoping.Always"/>.</summary>
    public SourceScoping SourceScoping { get; init; } = SourceScoping.Always;

    /// <summary>How offset pages are numbered. Defaults to <see cref="PageNumbering.OneBased"/>.</summary>
    public PageNumbering PageNumbering { get; init; } = PageNumbering.OneBased;

    /// <summary>
    /// Relevance window a sorted vector or hybrid search orders and pages over. Defaults to 1000.
    /// See <see cref="FerretOptions.WithSortedSearchCandidateLimit"/>.
    /// </summary>
    public int SortedSearchCandidateLimit { get; init; } = 1000;
}
