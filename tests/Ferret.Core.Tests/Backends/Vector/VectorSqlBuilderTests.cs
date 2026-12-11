using Ferret.Core.Backends.Vector;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.Vector;

public class VectorSqlBuilderTests
{
    [Fact]
    public void Builds_cosine_ordered_query_with_total_count()
    {
        var builder = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = builder.BuildRanking(new VectorSqlContext
        {
            SidecarTable = "products_vec",
            SidecarSchema = null,
            GroupColumn = "content_embedding",
            IdColumn = "id",
            KeyColumns = null,
            Limit = 10,
            Offset = 0,
            QueryVectorParameterName = "@qvec",
            EfSearch = 40,
            CandidateIdsParameterName = null,
            CandidateKeyParameterNames = null,
        });

        // total_count is a true count over the full (unbounded) candidate set, not a window over
        // the already-LIMIT-bounded KNN result — see docs/vector-filtering.md and
        // VectorOffsetPagingTests. The scalar subquery form keeps the ranked-rows subquery's
        // ORDER BY ... LIMIT untouched so the HNSW index scan is still eligible for it.
        frag.Sql.Should().Contain("SELECT COUNT(*) FROM \"products_vec\" s WHERE");
        frag.Sql.Should().Contain("AS total_count");
        frag.Sql.Should().Contain("<=> (@qvec)::vector");
        frag.Sql.Should().Contain("ORDER BY");
        frag.Sql.Should().Contain("LIMIT 10 OFFSET 0");
    }

    [Fact]
    public void Base_table_is_schema_qualified()
    {
        var builder = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = builder.BuildRanking(new VectorSqlContext
        {
            SidecarTable = "docs_vec",
            SidecarSchema = "traffic",
            GroupColumn = "content_embedding",
            IdColumn = "id",
            KeyColumns = null,
            Limit = 10,
            Offset = 0,
            QueryVectorParameterName = "@qvec",
            EfSearch = 40,
            CandidateIdsParameterName = null,
            CandidateKeyParameterNames = null,
            CandidatePredicateSql = "e.\"status\" = @f0",
            QuotedBaseTable = "\"traffic\".\"docs\"",
        });

        frag.Sql.Should().Contain("FROM \"traffic\".\"docs\" e WHERE");
    }

    private static VectorSqlContext SortCtx(string? sortSql, IReadOnlyList<string>? keys = null) => new()
    {
        SidecarTable = "products_vec",
        GroupColumn = "content_embedding",
        IdColumn = "id",
        KeyColumns = keys,
        Limit = 10,
        Offset = 20,
        QueryVectorParameterName = "@qvec",
        EfSearch = 40,
        QuotedBaseTable = "\"products\"",
        SortSql = sortSql,
        SortWindow = 500,
    };

    [Fact]
    public void Explicit_sort_orders_a_fixed_relevance_window_then_pages()
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions()).BuildRanking(SortCtx("e.\"name\" ASC")).Sql;

        // Issue #31: the KNN keeps ORDER BY <=> LIMIT (HNSW stays eligible) but over a window
        // that does not depend on the page; the outer query sorts and pages that window.
        sql.Should().Contain("ORDER BY s.\"content_embedding\" <=> (@qvec)::vector\n    LIMIT 500\n) knn")
           .And.Contain("LEFT JOIN \"products\" e ON e.\"id\" = knn.\"id\"")
           .And.Contain("SELECT knn.\"id\", COUNT(*) OVER() AS total_count")
           .And.Contain("ORDER BY e.\"name\" ASC, knn.distance, knn.\"id\"")
           .And.EndWith("LIMIT 10 OFFSET 20");
    }

    [Fact]
    public void Explicit_sort_on_composite_key_joins_every_key_column()
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions())
            .BuildRanking(SortCtx("e.\"name\" DESC", ["tenant_id", "id"])).Sql;

        sql.Should().Contain("ON e.\"tenant_id\" = knn.\"tenant_id\" AND e.\"id\" = knn.\"id\"")
           .And.Contain("ORDER BY e.\"name\" DESC, knn.distance, knn.\"tenant_id\", knn.\"id\"");
    }

    [Fact]
    public void No_sort_keeps_page_bounded_knn()
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions()).BuildRanking(SortCtx(null)).Sql;

        sql.Should().Contain("LIMIT 10 OFFSET 20\n) knn").And.NotContain("LEFT JOIN").And.NotContain("LIMIT 500");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("e.\"name\" ASC")]
    public void Without_count_emits_no_count(string? sortSql)
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions())
            .BuildRanking(SortCtx(sortSql) with { Count = false }).Sql;

        sql.Should().NotContain("COUNT(").And.NotContain("total_count");
    }
}
