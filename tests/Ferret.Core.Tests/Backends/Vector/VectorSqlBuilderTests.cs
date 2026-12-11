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
}
