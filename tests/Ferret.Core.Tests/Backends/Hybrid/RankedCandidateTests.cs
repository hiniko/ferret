using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Backends.Vector;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.Hybrid;

public class RankedCandidateTests
{
    [Fact]
    public void Vector_ranked_candidate_has_rnk_threshold_and_nested_knn()
    {
        var b = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "vdocs", KeyColumns = new[] { "id" }, SearchTerm = "x",
                Depth = 100, CteName = "vec", QueryVectorParameterName = "@qvec",
                ConfidenceThreshold = 0.3,
            },
            sidecarTable: "vdocs_vec", groupColumn: "content_embedding");

        frag.Sql.Should().Contain("row_number() OVER (ORDER BY");
        frag.Sql.Should().Contain("<=> (@qvec)::vector");
        frag.Sql.Should().Contain("LIMIT 100");
        frag.Sql.Should().Contain("0.3");
        frag.Sql.Should().NotContain("total_count");
        frag.Sql.Should().NotContain("WITH ");
    }

    [Fact]
    public void Vector_ranked_candidate_omits_threshold_when_null()
    {
        var b = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions());
        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "vdocs", KeyColumns = new[] { "id" }, SearchTerm = "x",
                Depth = 50, CteName = "vec", QueryVectorParameterName = "@qvec",
            },
            sidecarTable: "vdocs_vec", groupColumn: "content_embedding");

        frag.Sql.Should().Contain("LIMIT 50");
        frag.Sql.Should().NotContain("::vector <=");   // no distance threshold gate
    }

    [Fact]
    public void FullText_ranked_candidate_has_rnk_threshold_and_limit()
    {
        var groups = new List<FullTextGroup>
        {
            new()
            {
                Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ],
            }
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "blue widget",
            Groups = groups, Limit = 0, Offset = 0,
        };

        var b = new FullTextSqlBuilder(new PostgresDialect(), new FullTextOptions());
        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "blue widget",
                Depth = 100, CteName = "ft", ConfidenceThreshold = 0.05,
            },
            ctx);

        frag.Sql.Should().Contain("row_number() OVER (ORDER BY");
        frag.Sql.Should().Contain("ts_rank_cd");
        frag.Sql.Should().Contain("LIMIT 100");
        frag.Sql.Should().Contain("0.05");
        frag.Sql.Should().NotContain("total_count");
        frag.Parameters.Should().ContainSingle(p => p.Key == "@q");
    }

    [Fact]
    public void FullText_ranked_candidate_omits_threshold_when_null()
    {
        var groups = new List<FullTextGroup>
        {
            new()
            {
                Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ],
            }
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 0, Offset = 0,
        };

        var b = new FullTextSqlBuilder(new PostgresDialect(), new FullTextOptions());
        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "x",
                Depth = 25, CteName = "ft",
            },
            ctx);

        frag.Sql.Should().Contain("LIMIT 25");
        frag.Sql.Should().NotContain(">=");
    }

    [SearchableEntity]
    private sealed class Product : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
        [Searchable(Weight = 2.0f)] public string Sku { get; init; } = "";
    }

    private static EntityModel Model() => EntityRegistry
        .Build([typeof(Product)], new SnakeCaseNamingStrategy())
        .Get<Product>();

    [Fact]
    public void Trigram_ranked_candidate_has_rnk_threshold_and_limit()
    {
        var b = new TrigramSqlBuilder(new PostgresDialect(), new TrigramOptions());
        var ctx = new SearchContext
        {
            Properties = Model().SearchableProperties,
            SearchTerm = "blue",
            IdColumn = Model().KeyColumnName,
            QuotedTable = Model().QuotedTable(new PostgresDialect()),
        };

        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "blue",
                Depth = 100, CteName = "tri", ConfidenceThreshold = 0.2,
            },
            ctx);

        frag.Sql.Should().Contain("row_number() OVER (ORDER BY");
        frag.Sql.Should().Contain("<<->");
        frag.Sql.Should().Contain("LIMIT 100");
        frag.Sql.Should().Contain("distance");
        frag.Sql.Should().Contain("0.2");
        frag.Sql.Should().NotContain("total_count");
        frag.Parameters.Should().Contain(p => p.Key == "@p0");
    }

    [Fact]
    public void Trigram_ranked_candidate_uses_max_distance_when_threshold_null()
    {
        var b = new TrigramSqlBuilder(new PostgresDialect(), new TrigramOptions());
        var ctx = new SearchContext
        {
            Properties = Model().SearchableProperties,
            SearchTerm = "blue",
            IdColumn = Model().KeyColumnName,
            QuotedTable = Model().QuotedTable(new PostgresDialect()),
        };

        var frag = b.BuildRankedCandidate(
            new RankedCandidateRequest
            {
                SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "blue",
                Depth = 40, CteName = "tri",
            },
            ctx);

        frag.Sql.Should().Contain("LIMIT 40");
        frag.Sql.Should().Contain("0.65");   // 1 - 0.35 default MaxDistance
    }

    [Fact]
    public void FullText_ranked_candidate_joins_scope()
    {
        var frag = new FullTextSqlBuilder(new PostgresDialect(), new FullTextOptions())
            .BuildRankedCandidate(FullTextRequest(), FullTextCtx() with { CandidatePredicateSql = "e.\"tenant_id\" = @f0" });

        frag.Sql.Should().StartWith("WITH candidates_ids AS (SELECT e.\"id\" AS id FROM \"products\" e WHERE e.\"tenant_id\" = @f0)\n");
        var join = frag.Sql.IndexOf("INNER JOIN candidates_ids c ON c.id = s.\"id\"", StringComparison.Ordinal);
        join.Should().BeGreaterThan(frag.Sql.IndexOf("FROM \"products_search\" s", StringComparison.Ordinal));
        join.Should().BeLessThan(frag.Sql.IndexOf(") candidates", StringComparison.Ordinal), "the join restricts the inner ranked select");
    }

    [Fact]
    public void Trigram_ranked_candidate_joins_scope()
    {
        var frag = new TrigramSqlBuilder(new PostgresDialect(), new TrigramOptions())
            .BuildRankedCandidate(TrigramRequest(), TrigramCtx() with { CandidatePredicateSql = "e.\"sku\" = @f0" });

        frag.Sql.Should().StartWith("WITH candidates AS (SELECT e.\"id\" FROM \"products\" e WHERE e.\"sku\" = @f0)\n");
        frag.Sql.Should().Contain("INNER JOIN candidates cnd ON cnd.\"id\" = e.\"id\"");
    }

    [Fact]
    public void Vector_ranked_candidate_scope_stays_inside_knn()
    {
        var frag = new VectorSqlBuilder(new PostgresDialect(), new VectorOptions()).BuildRankedCandidate(
            VectorRequest() with { ScopePredicateSql = "e.\"region\" = @f0", QuotedSourceTable = "\"vdocs\"" },
            sidecarTable: "vdocs_vec", groupColumn: "content_embedding");

        const string exists = "EXISTS (SELECT 1 FROM \"vdocs\" e WHERE e.\"id\" = s.\"id\" AND (e.\"region\" = @f0))";
        frag.Sql.Should().Contain(exists).And.NotContain("WITH ");
        // The first ORDER BY is the outer row_number(); the KNN ORDER BY is the inner, last one.
        frag.Sql.IndexOf(exists, StringComparison.Ordinal)
            .Should().BeLessThan(frag.Sql.LastIndexOf("ORDER BY s.", StringComparison.Ordinal));
        frag.Sql[frag.Sql.IndexOf("LIMIT 100", StringComparison.Ordinal)..].Should().NotContain("EXISTS");
    }

    [Fact]
    public void No_scope_is_byte_identical_to_today()
    {
        // Captured from the pre-scoping builders: no scope must change nothing.
        new VectorSqlBuilder(new PostgresDialect(), new VectorOptions())
            .BuildRankedCandidate(VectorRequest(), "vdocs_vec", "content_embedding").Sql.Should().Be("""
                SELECT v."id", row_number() OVER (ORDER BY v.ferret_distance, v."id") AS rnk
                FROM (
                    SELECT s."id", s."content_embedding" <=> (@qvec)::vector AS ferret_distance
                    FROM "vdocs_vec" s
                    WHERE s."content_embedding" IS NOT NULL AND s."content_embedding" <=> (@qvec)::vector <= 0.3
                    ORDER BY s."content_embedding" <=> (@qvec)::vector
                    LIMIT 100
                ) v
                """);

        new FullTextSqlBuilder(new PostgresDialect(), new FullTextOptions())
            .BuildRankedCandidate(FullTextRequest(), FullTextCtx()).Sql.Should().Be("""
                SELECT id, row_number() OVER (ORDER BY rank DESC, id) AS rnk
                FROM (
                    SELECT s."id" AS id, GREATEST(ts_rank_cd(s."content_tsv", q_0.q)) AS rank
                    FROM "products_search" s
                    CROSS JOIN (SELECT websearch_to_tsquery('english', @q) AS q) q_0
                    WHERE s."content_tsv" @@ q_0.q
                ) candidates
                WHERE rank >= 0.05
                ORDER BY rank DESC, id LIMIT 100
                """);

        new TrigramSqlBuilder(new PostgresDialect(), new TrigramOptions())
            .BuildRankedCandidate(TrigramRequest(), TrigramCtx()).Sql.Should().Be("""
                SELECT "id", row_number() OVER (ORDER BY distance ASC, "id") AS rnk
                FROM (
                  SELECT sr."id", sr.distance FROM (
                    SELECT "id", MIN(distance) AS distance FROM (
                  SELECT e."id", @p0 <<-> (e."name")::text AS distance
                  FROM "products" e
                      UNION ALL
                  SELECT e."id", @p1 <<-> (e."sku")::text AS distance
                  FROM "products" e
                    ) field_matches GROUP BY "id"
                  ) sr
                  WHERE sr.distance <= 0.2
                  ORDER BY sr.distance, sr."id"
                  LIMIT 100
                ) ranked
                """);
    }

    private static RankedCandidateRequest VectorRequest() => new()
    {
        SourceTable = "vdocs", KeyColumns = new[] { "id" }, SearchTerm = "x",
        Depth = 100, CteName = "vec", QueryVectorParameterName = "@qvec", ConfidenceThreshold = 0.3,
    };

    private static RankedCandidateRequest FullTextRequest() => new()
    {
        SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "blue widget",
        Depth = 100, CteName = "ft", ConfidenceThreshold = 0.05,
    };

    private static FullTextSqlContext FullTextCtx() => new()
    {
        SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "blue widget",
        Limit = 0, Offset = 0,
        Groups =
        [
            new()
            {
                Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ],
            },
        ],
    };

    private static RankedCandidateRequest TrigramRequest() => new()
    {
        SourceTable = "products", KeyColumns = new[] { "id" }, SearchTerm = "blue",
        Depth = 100, CteName = "tri", ConfidenceThreshold = 0.2,
    };

    private static SearchContext TrigramCtx() => new()
    {
        Properties = Model().SearchableProperties,
        SearchTerm = "blue",
        IdColumn = Model().KeyColumnName,
        QuotedTable = Model().QuotedTable(new PostgresDialect()),
    };
}
