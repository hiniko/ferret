using Ferret.Core.Backends.Hybrid;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.Hybrid;

public class HybridSqlBuilderTests
{
    [Fact]
    public void Composes_ctes_union_and_rrf()
    {
        var b = new HybridSqlBuilder(new PostgresDialect());
        var frag = b.Build(new HybridSqlContext
        {
            KeyColumns = new[] { "id" },
            Limit = 20, Offset = 0, RrfK = 60,
            Backends = new[]
            {
                new HybridBackendFragment { CteName = "ft",  Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY rank DESC) AS rnk FROM ftcore", System.Array.Empty<System.Collections.Generic.KeyValuePair<string, object?>>()), Weight = 1.0 },
                new HybridBackendFragment { CteName = "vec", Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY d) AS rnk FROM veccore", System.Array.Empty<System.Collections.Generic.KeyValuePair<string, object?>>()), Weight = 2.0 },
            },
        });

        frag.Sql.Should().Contain("WITH ft AS");
        frag.Sql.Should().Contain("vec AS");
        frag.Sql.Should().Contain("UNION ALL");
        frag.Sql.Should().Contain("(60 + r.rnk)");
        frag.Sql.Should().Contain("COUNT(*) OVER() AS total_count");
        frag.Sql.Should().Contain("ORDER BY rrf DESC");
        frag.Sql.Should().Contain("LIMIT 20 OFFSET 0");
    }

    [Fact]
    public void Fused_order_has_key_tiebreaker_for_stable_paging()
    {
        var b = new HybridSqlBuilder(new PostgresDialect());
        var frag = b.Build(new HybridSqlContext
        {
            KeyColumns = new[] { "id" },
            Limit = 20, Offset = 0, RrfK = 60,
            Backends = new[]
            {
                new HybridBackendFragment { CteName = "ft",  Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY rank DESC) AS rnk FROM ftcore", System.Array.Empty<System.Collections.Generic.KeyValuePair<string, object?>>()), Weight = 1.0 },
            },
        });

        frag.Sql.Should().Contain("ORDER BY rrf DESC, ");
        frag.Sql.Should().MatchRegex("ORDER BY rrf DESC,\\s*\"id\"");
    }

    [Fact]
    public void Merges_backend_parameters()
    {
        var b = new HybridSqlBuilder(new PostgresDialect());
        var frag = b.Build(new HybridSqlContext
        {
            KeyColumns = new[] { "id" }, Limit = 10, Offset = 0, RrfK = 60,
            Backends = new[]
            {
                new HybridBackendFragment { CteName = "ft", Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY rank DESC) AS rnk FROM x", new[] { new System.Collections.Generic.KeyValuePair<string, object?>("@q", "hi") }), Weight = 1.0 },
            },
        });
        frag.Parameters.Should().ContainSingle(p => p.Key == "@q");
    }

    [Fact]
    public void Explicit_sort_orders_top_window_by_sort_then_rrf_then_key()
    {
        var b = new HybridSqlBuilder(new PostgresDialect());
        var sql = b.Build(new HybridSqlContext
        {
            KeyColumns = new[] { "id" },
            Limit = 20, Offset = 40, RrfK = 60,
            Backends = new[]
            {
                new HybridBackendFragment { CteName = "ft",  Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY rank DESC) AS rnk FROM ftcore", System.Array.Empty<System.Collections.Generic.KeyValuePair<string, object?>>()), Weight = 1.0 },
            },
            QuotedSourceTable = "\"products\"",
            SortSql = "e.\"name\" ASC",
            SortWindow = 300,
        }).Sql;

        // Issue #31: a fixed relevance window (top 300 by rrf), sorted, then paged.
        sql.Should().Contain("win AS (SELECT \"id\", rrf FROM fused ORDER BY rrf DESC, \"id\" LIMIT 300)")
           .And.Contain("SELECT w.\"id\", COUNT(*) OVER() AS total_count")
           .And.Contain("FROM win w LEFT JOIN \"products\" e ON e.\"id\" = w.\"id\"")
           .And.Contain("ORDER BY e.\"name\" ASC, w.rrf DESC, w.\"id\"")
           .And.EndWith("LIMIT 20 OFFSET 40");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("e.\"name\" ASC")]
    public void Without_count_emits_no_count_window(string? sortSql)
    {
        var sql = new HybridSqlBuilder(new PostgresDialect()).Build(new HybridSqlContext
        {
            KeyColumns = new[] { "id" },
            Limit = 21, Offset = 40, RrfK = 60,
            Backends = new[]
            {
                new HybridBackendFragment { CteName = "ft",  Body = new SearchSqlFragment("SELECT id, row_number() OVER (ORDER BY rank DESC) AS rnk FROM ftcore", System.Array.Empty<System.Collections.Generic.KeyValuePair<string, object?>>()), Weight = 1.0 },
            },
            QuotedSourceTable = "\"products\"",
            SortSql = sortSql,
            SortWindow = 300,
            Count = false,
        }).Sql;

        sql.Should().NotContain("COUNT(").And.NotContain("total_count").And.EndWith("LIMIT 21 OFFSET 40");
    }
}
