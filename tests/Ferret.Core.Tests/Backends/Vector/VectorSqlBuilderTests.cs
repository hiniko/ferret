using Ferret.Core.Backends.Vector;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.Vector;

public class VectorSqlBuilderTests
{
    [Fact]
    public void Builds_cosine_ordered_query_without_a_count()
    {
        var builder = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = builder.BuildRanking(new VectorSqlContext
        {
            SidecarTable = "products_vec",
            SidecarSchema = null,
            GroupColumn = "content_embedding",
            IdColumn = "id",
            KeyColumns = null,
            Limit = 26,
            Offset = 0,
            QueryVectorParameterName = "@qvec",
            EfSearch = 40,
            CandidateIdsParameterName = null,
            CandidateKeyParameterNames = null,
        });

        frag.Sql.Should().NotContain("total_count");
        frag.Sql.Should().NotContain("COUNT(");
        frag.Sql.Should().Contain("<=> (@qvec)::vector");
        frag.Sql.Should().Contain("LIMIT 26 OFFSET 0");
        // Index path: the window orders by distance alone, so HNSW can serve it; the page is
        // re-sorted with the key for a stable order within it.
        frag.Sql.Should().Contain("ORDER BY s.\"content_embedding\" <=> (@qvec)::vector\n");
        frag.Sql.Should().Contain("ORDER BY knn.ferret_distance, knn.\"id\"");
    }

    [Fact]
    public void Key_column_named_distance_does_not_collide_with_the_internal_alias()
    {
        var builder = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = builder.BuildRanking(new VectorSqlContext
        {
            SidecarTable = "products_vec",
            GroupColumn = "content_embedding",
            IdColumn = "distance",
            Limit = 26,
            Offset = 0,
            QueryVectorParameterName = "@qvec",
            EfSearch = 40,
        });

        frag.Sql.Should().Contain("AS ferret_distance");
        frag.Sql.Should().NotContain("AS distance");
        frag.Sql.Should().Contain("ORDER BY knn.ferret_distance, knn.\"distance\"");
    }

    [Fact]
    public void Key_tiebreak_orders_the_window_by_distance_then_key()
    {
        var builder = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = builder.BuildRanking(new VectorSqlContext
        {
            SidecarTable = "products_vec",
            GroupColumn = "content_embedding",
            IdColumn = "id",
            Limit = 26,
            Offset = 0,
            QueryVectorParameterName = "@qvec",
            EfSearch = 40,
            KeyTiebreak = true,
        });

        // Exact scan: ties are cut by key inside the window, so none straddle a page boundary.
        frag.Sql.Should().Contain("ORDER BY s.\"content_embedding\" <=> (@qvec)::vector, s.\"id\"\n");
        frag.Sql.Should().Contain("ORDER BY knn.ferret_distance, knn.\"id\"");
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
           .And.Contain("SELECT knn.\"id\"\n")
           .And.NotContain("total_count")
           .And.Contain("ORDER BY e.\"name\" ASC, knn.ferret_distance, knn.\"id\"")
           .And.EndWith("LIMIT 10 OFFSET 20");
    }

    [Fact]
    public void Explicit_sort_on_composite_key_joins_every_key_column()
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions())
            .BuildRanking(SortCtx("e.\"name\" DESC", ["tenant_id", "id"])).Sql;

        sql.Should().Contain("ON e.\"tenant_id\" = knn.\"tenant_id\" AND e.\"id\" = knn.\"id\"")
           .And.Contain("ORDER BY e.\"name\" DESC, knn.ferret_distance, knn.\"tenant_id\", knn.\"id\"");
    }

    [Fact]
    public void No_sort_keeps_page_bounded_knn()
    {
        var sql = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions()).BuildRanking(SortCtx(null)).Sql;

        sql.Should().Contain("LIMIT 10 OFFSET 20\n) knn").And.NotContain("LEFT JOIN").And.NotContain("LIMIT 500");
    }
}
