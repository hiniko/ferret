using System.Globalization;
using System.Text;

namespace Ferret.Core.Backends.Hybrid;

internal sealed record HybridSqlContext
{
    public required IReadOnlyList<string> KeyColumns { get; init; }
    public required int Limit { get; init; }
    public required int Offset { get; init; }
    public required int RrfK { get; init; }

    /// <summary>Also select the fused 1-based position as <c>rnk</c> (multi-search joins and orders on it).</summary>
    public bool EmitRank { get; init; }
    public required IReadOnlyList<HybridBackendFragment> Backends { get; init; }

    /// <summary>
    /// Compiled caller sort against the source table aliased <c>e</c>, or <c>null</c> for fused
    /// rank order. When set, the top <see cref="SortWindow"/> fused rows are ordered by it, then
    /// rrf, then key, and paged (issue #31).
    /// </summary>
    public string? SortSql { get; init; }

    /// <summary>How many top fused rows a sorted search orders and pages over.</summary>
    public int SortWindow { get; init; }

    /// <summary>Source table, quoted and schema-qualified; required with <see cref="SortSql"/>.</summary>
    public string? QuotedSourceTable { get; init; }
}

internal sealed record HybridBackendFragment
{
    public required string CteName { get; init; }
    public required SearchSqlFragment Body { get; init; }
    public required double Weight { get; init; }

    /// <summary>Key columns as the CTE exposes them when they differ from the context's (full-text aliases a single key as <c>id</c>).</summary>
    public IReadOnlyList<string>? CteKeyColumns { get; init; }
}

internal sealed class HybridSqlBuilder
{
    private readonly ISqlDialect _dialect;

    public HybridSqlBuilder(ISqlDialect dialect) => _dialect = dialect;

    public SearchSqlFragment Build(HybridSqlContext ctx)
    {
        var keyCols = string.Join(", ", ctx.KeyColumns.Select(_dialect.QuoteIdentifier));

        var sb = new StringBuilder();
        sb.Append("WITH ");
        for (var i = 0; i < ctx.Backends.Count; i++)
        {
            var backend = ctx.Backends[i];
            sb.Append(backend.CteName).Append(" AS (").Append(backend.Body.Sql).Append(')');
            sb.Append(',').Append('\n');
        }

        sb.Append("fused AS (\n");
        sb.Append("  SELECT ").Append(keyCols).Append(",\n");
        sb.Append("         SUM(r.w * 1.0 / (").Append(ctx.RrfK).Append(" + r.rnk)) AS rrf,\n");
        sb.Append("         COUNT(*) OVER() AS total_count\n");
        sb.Append("  FROM (\n");
        for (var i = 0; i < ctx.Backends.Count; i++)
        {
            var backend = ctx.Backends[i];
            var w = backend.Weight.ToString(CultureInfo.InvariantCulture);
            var cteKeys = backend.CteKeyColumns is { } src
                ? string.Join(", ", src.Select((c, k) => $"{_dialect.QuoteIdentifier(c)} AS {_dialect.QuoteIdentifier(ctx.KeyColumns[k])}"))
                : keyCols;
            sb.Append("    SELECT ").Append(cteKeys).Append(", rnk, ").Append(w).Append(" AS w FROM ").Append(backend.CteName);
            if (i < ctx.Backends.Count - 1)
                sb.Append("\n    UNION ALL");
            sb.Append('\n');
        }
        sb.Append("  ) r\n");
        sb.Append("  GROUP BY ").Append(keyCols).Append('\n');
        sb.Append(")\n");
        if (ctx.SortSql is { } sortSql)
        {
            // A fixed window of the best fused rows (independent of the page, so pages stay
            // disjoint), sorted then paged; total_count is the window size. LEFT JOIN: the sort
            // reads values from the source row, never filters.
            var wKeys = string.Join(", ", ctx.KeyColumns.Select(c => $"w.{_dialect.QuoteIdentifier(c)}"));
            var join = string.Join(" AND ", ctx.KeyColumns.Select(c =>
            {
                var q = _dialect.QuoteIdentifier(c);
                return $"e.{q} = w.{q}";
            }));
            sb.Append(", win AS (SELECT ").Append(keyCols).Append(", rrf FROM fused ORDER BY rrf DESC, ").Append(keyCols)
              .Append(" LIMIT ").Append(ctx.SortWindow).Append(")\n");
            sb.Append("SELECT ").Append(wKeys).Append(", COUNT(*) OVER() AS total_count\n");
            sb.Append("FROM win w LEFT JOIN ").Append(ctx.QuotedSourceTable).Append(" e ON ").Append(join).Append('\n');
            sb.Append("ORDER BY ").Append(sortSql).Append(", w.rrf DESC, ").Append(wKeys).Append('\n');
        }
        else
        {
            sb.Append("SELECT ").Append(keyCols).Append(", total_count");
            if (ctx.EmitRank)
                sb.Append(", ROW_NUMBER() OVER (ORDER BY rrf DESC, ").Append(keyCols).Append(") AS rnk");
            sb.Append('\n');
            sb.Append("FROM fused\n");
            sb.Append("ORDER BY rrf DESC, ").Append(keyCols).Append('\n');
        }
        sb.Append("LIMIT ").Append(ctx.Limit).Append(" OFFSET ").Append(ctx.Offset);

        var parameters = ctx.Backends
            .SelectMany(b => b.Body.Parameters)
            .ToList();

        return new SearchSqlFragment(sb.ToString(), parameters);
    }
}
