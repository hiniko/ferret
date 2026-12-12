using System.Reflection;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Backends.Vector;

namespace Ferret.Core.Configuration;

public sealed class FerretOptions
{
    internal List<Assembly> ScannedAssemblies { get; } = [];
    internal Type NamingStrategyType { get; private set; } = typeof(SnakeCaseNamingStrategy);
    internal bool TrigramEnabled { get; private set; }
    internal TrigramOptions Trigram { get; } = new();
    internal bool FullTextEnabled { get; private set; }
    internal FullTextOptions FullText { get; } = new();
    internal bool VectorEnabled { get; private set; }
    internal VectorOptions Vector { get; } = new();
    internal bool HybridEnabled { get; private set; }
    internal HybridOptions Hybrid { get; } = new();
    internal int DefaultLimit { get; private set; } = 25;
    internal int MaxLimit { get; private set; } = 100;
    internal int SlowQueryThresholdMs { get; private set; } = 500;
    internal bool LogStatements { get; private set; }
    internal string FerretSchema { get; private set; } = "public";
    internal SourceScoping SourceScoping { get; private set; } = SourceScoping.Always;
    internal PageNumbering PageNumbering { get; private set; } = PageNumbering.OneBased;
    internal int SortedSearchCandidateLimit { get; private set; } = 1000;

    /// <summary>The largest value <see cref="WithSortedSearchCandidateLimit"/> accepts: 100,000.</summary>
    public const int MaxSortedSearchCandidateLimit = 100_000;

    /// <summary>Base-filter configuration: soft-delete convention and app-wide disables.</summary>
    public BaseFilterOptions BaseFilters { get; } = new();

    /// <summary>Caller-input fault handling: register an <see cref="IFerretFaultHandler"/>.</summary>
    public FerretFaultOptions Faults { get; } = new();

    public FerretOptions WithPaginationDefaults(int defaultLimit, int maxLimit)
    {
        if (defaultLimit <= 0) throw new ArgumentOutOfRangeException(nameof(defaultLimit));
        if (maxLimit < defaultLimit) throw new ArgumentOutOfRangeException(nameof(maxLimit));
        DefaultLimit = defaultLimit;
        MaxLimit = maxLimit;
        return this;
    }

    /// <summary>
    /// Queries exceeding this duration are logged at <see cref="Microsoft.Extensions.Logging.LogLevel.Warning"/>.
    /// Default 500ms. Set to <c>0</c> or negative to disable.
    /// </summary>
    public FerretOptions WithSlowQueryThreshold(int thresholdMs)
    {
        SlowQueryThresholdMs = thresholdMs;
        return this;
    }

    /// <summary>
    /// When enabled, compiled SQL statements are attached to the <c>db.statement</c> activity tag
    /// and emitted at <see cref="Microsoft.Extensions.Logging.LogLevel.Debug"/>. Off by default — statements
    /// may contain identifiers and parameter shapes that should not appear in shared trace backends.
    /// </summary>
    public FerretOptions WithStatementLogging(bool enabled = true)
    {
        LogStatements = enabled;
        return this;
    }

    public FerretOptions ScanAssembly(Assembly asm)
    {
        if (!ScannedAssemblies.Contains(asm)) ScannedAssemblies.Add(asm);
        return this;
    }

    public FerretOptions UseNamingStrategy<T>() where T : INamingStrategy, new()
    {
        NamingStrategyType = typeof(T);
        return this;
    }

    /// <summary>
    /// Schema holding Ferret's own objects (<c>ferret_reindex_jobs</c>, <c>ferret_vector_versions</c>).
    /// Default <c>public</c>. Created by the Ferret DDL when it is not <c>public</c>.
    /// </summary>
    /// <remarks>Case-sensitive: Ferret quotes the name, so <c>Public</c> is a different schema from <c>public</c>.</remarks>
    public FerretOptions UseFerretSchema(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            throw new ArgumentException("Schema must not be null or blank.", nameof(schema));
        FerretSchema = schema;
        return this;
    }

    /// <summary>
    /// When full-text and vector search join the source table. Default
    /// <see cref="Configuration.SourceScoping.Always"/>, which lets Postgres row-level security
    /// and filters bound totals and pages. <see cref="Configuration.SourceScoping.WhenFiltered"/>
    /// skips the join for unfiltered searches; use it only with no RLS on searchable tables.
    /// </summary>
    public FerretOptions UseSourceScoping(SourceScoping mode)
    {
        SourceScoping = mode;
        return this;
    }

    /// <summary>
    /// How offset page numbers are counted, on the wire and in <c>PagedQuery.Page</c>. Default
    /// <see cref="Abstractions.Configuration.PageNumbering.OneBased"/>.
    /// </summary>
    public FerretOptions UsePageNumbering(PageNumbering numbering)
    {
        PageNumbering = numbering;
        return this;
    }

    /// <summary>
    /// How many of the most relevant results a vector or hybrid search with an explicit
    /// <c>sort</c> orders and pages over. Default 1000. Vector search has no match threshold, so
    /// the sort cannot run over "every match": Ferret takes the top <paramref name="limit"/>
    /// rows by relevance, orders them by the sort, then pages. <c>TotalCount</c> is the size of
    /// that window and pages past it are empty. Trigram and full-text sort every match and
    /// ignore this. Must be between 1 and <see cref="MaxSortedSearchCandidateLimit"/> (100,000);
    /// hybrid search fetches this many rows times <c>CandidateDepth</c> from each backend.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is below 1 or above
    /// <see cref="MaxSortedSearchCandidateLimit"/>.</exception>
    public FerretOptions WithSortedSearchCandidateLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxSortedSearchCandidateLimit);
        SortedSearchCandidateLimit = limit;
        return this;
    }

    public FerretOptions UseTrigramSearch(Action<TrigramOptions>? configure = null)
    {
        TrigramEnabled = true;
        configure?.Invoke(Trigram);
        return this;
    }

    public FerretOptions UseFullTextSearch(Action<FullTextOptions>? configure = null)
    {
        FullTextEnabled = true;
        configure?.Invoke(FullText);
        return this;
    }

    public FerretOptions UseVectorSearch(Action<VectorOptions>? configure = null)
    {
        VectorEnabled = true;
        configure?.Invoke(Vector);
        return this;
    }

    public FerretOptions UseHybridSearch(Action<HybridOptions>? configure = null)
    {
        HybridEnabled = true;
        configure?.Invoke(Hybrid);
        return this;
    }
}
