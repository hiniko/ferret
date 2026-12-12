using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.FullText;

public sealed class FullTextSqlBuilderTests
{
    private static readonly ISqlDialect Dialect = new PostgresDialect();
    private static readonly FullTextOptions Opts = new();

    private static FullTextSqlContext CountCtx(bool includeCount) => new()
    {
        SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
        Groups =
        [
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        ],
        Limit = 10, Offset = 0, IncludeTotalCount = includeCount,
    };

    [Fact]
    public void Ranking_omits_count_unless_requested()
    {
        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(CountCtx(false)).Sql;
        sql.Should().NotContain("total_count");

        var empty = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(CountCtx(false) with { Groups = [] }).Sql;
        empty.Should().NotContain("total_count");
    }

    [Fact]
    public void Ranking_with_IncludeTotalCount_keeps_window()
    {
        new FullTextSqlBuilder(Dialect, Opts).BuildRanking(CountCtx(true)).Sql
            .Should().Contain("COUNT(*) OVER() AS total_count");
    }

    [Fact]
    public void Single_group_emits_expected_sql()
    {
        var groups = new List<FullTextGroup>
        {
            new()
            {
                Name = "content",
                FullTextConfig = "english",
                Reindex = ReindexMode.Inline,
                Properties =
                [
                    new() { PropertyName = "Name",        ColumnName = "name",        Weight = FullTextWeightBucket.A },
                    new() { PropertyName = "Description", ColumnName = "description", Weight = FullTextWeightBucket.B },
                ],
            }
        };

        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"",
            IdColumn = "id",
            SearchTerm = "blue widget",
            Groups = groups,
            Limit = 25,
            Offset = 0,
        };

        var fragment = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx);

        fragment.Sql.Should().Contain("FROM \"products_search\"")
                  .And.Contain("websearch_to_tsquery('english',")
                  .And.Contain("ts_rank_cd(s.\"content_tsv\"")
                  .And.Contain("ORDER BY rank DESC");
        fragment.Parameters.Should().ContainSingle(p => p.Key == "@q" && (string)p.Value! == "blue widget");
    }

    [Fact]
    public void Multi_group_distinct_configs_emit_one_cross_join_per_config()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
            new() { Name = "tags",    FullTextConfig = "simple",  Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Tags", ColumnName = "tags", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("websearch_to_tsquery('english',")
           .And.Contain("websearch_to_tsquery('simple',")
           .And.Contain("GREATEST(");
    }

    [Fact]
    public void Sum_combinator_emits_addition_instead_of_GREATEST()
    {
        var opts = new FullTextOptions { GroupCombinator = GroupCombinator.Sum };
        var groups = new List<FullTextGroup>
        {
            new() { Name = "g1", FullTextConfig = "simple", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "A", ColumnName = "a", Weight = FullTextWeightBucket.A } ] },
            new() { Name = "g2", FullTextConfig = "simple", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "B", ColumnName = "b", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
        };

        var sql = new FullTextSqlBuilder(Dialect, opts).BuildRanking(ctx).Sql;

        sql.Should().NotContain("GREATEST(").And.Contain(" + ");
    }

    [Fact]
    public void CandidateIds_filter_inner_joins_against_candidates()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
            CandidateIdsParameterName = "@candidate_ids",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("unnest(@candidate_ids)")
           .And.Contain("INNER JOIN candidates");
    }

    [Fact]
    public void CompositeKey_candidate_filter_emits_ordinality_unnest_and_multicol_join()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "tenant_id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
            KeyColumns = ["tenant_id", "id"],
            CandidateKeyParameterNames = ["@candidate_k0", "@candidate_k1"],
            CandidateIdsParameterName = "@candidate_k0",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("WITH ORDINALITY")
           .And.Contain("unnest(@candidate_k0)")
           .And.Contain("unnest(@candidate_k1)")
           .And.Contain("USING (ord)")
           .And.Contain("c.\"tenant_id\" = s.\"tenant_id\"")
           .And.Contain("c.\"id\" = s.\"id\"")
           .And.Contain(" AND ");
    }

    [Fact]
    public void CandidatePredicate_pushes_filter_into_candidates_ids_cte_without_materialising_keys()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
            CandidatePredicateSql = "e.\"sku\" = @f0",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        // The predicate lives inside candidates_ids (a base-table select), not a separate
        // filter query — proving this is a single round trip, not filter-then-fetch.
        sql.Should().Contain("WITH candidates_ids AS (SELECT")
           .And.Contain("FROM \"products\" e WHERE e.\"sku\" = @f0")
           .And.Contain("INNER JOIN candidates_ids c ON")
           .And.NotContain("unnest(");
    }

    [Fact]
    public void CandidatePredicate_combines_with_CandidateIds_by_intersection()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
            CandidateIdsParameterName = "@candidate_ids",
            CandidatePredicateSql = "e.\"sku\" = @f0",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("FROM \"products\" e WHERE e.\"sku\" = @f0 AND e.\"id\" = ANY(@candidate_ids)");
    }

    [Fact]
    public void CandidatePredicate_on_composite_key_projects_all_key_columns_even_without_candidate_array()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "tenant_id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
            KeyColumns = ["tenant_id", "id"],
            CandidatePredicateSql = "e.\"sku\" = @f0",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        // Regression: a predicate-only (no candidate key array) composite-key CTE must still
        // project every key column, and the join must match on all of them — not silently
        // degrade to the single id column.
        sql.Should().Contain("SELECT e.\"tenant_id\", e.\"id\" FROM \"products\" e WHERE e.\"sku\" = @f0")
           .And.Contain("c.\"tenant_id\" = s.\"tenant_id\"")
           .And.Contain("c.\"id\" = s.\"id\"");
    }

    [Theory]
    [InlineData(FullTextParser.Websearch, "websearch_to_tsquery")]
    [InlineData(FullTextParser.Plain,     "plainto_tsquery")]
    [InlineData(FullTextParser.Phrase,    "phraseto_tsquery")]
    [InlineData(FullTextParser.Raw,       "to_tsquery")]
    public void Parser_option_selects_tsquery_function(FullTextParser parser, string expectedFn)
    {
        var opts = new FullTextOptions { DefaultParser = parser };
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "N", ColumnName = "n", Weight = FullTextWeightBucket.A } ] },
        };
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = groups, Limit = 10, Offset = 0,
        };

        new FullTextSqlBuilder(Dialect, opts).BuildRanking(ctx).Sql
            .Should().Contain(expectedFn + "(");
    }

    [Fact]
    public void Source_table_is_schema_qualified_in_predicate_and_empty_paths()
    {
        var groups = new List<FullTextGroup>
        {
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Body", ColumnName = "body", Weight = FullTextWeightBucket.A } ] },
        };
        FullTextSqlContext Ctx(IReadOnlyList<FullTextGroup> g, string? predicate) => new()
        {
            SourceTable = "campaigns", QuotedSourceTable = "\"traffic\".\"campaigns\"",
            IdColumn = "id", SearchTerm = "x", Groups = g, Limit = 10, Offset = 0,
            SidecarSchema = "traffic", CandidatePredicateSql = predicate,
        };
        var b = new FullTextSqlBuilder(Dialect, Opts);

        var sql = b.BuildRanking(Ctx(groups, "e.\"status\" = @f0")).Sql;
        sql.Should().Contain("FROM \"traffic\".\"campaigns\" e WHERE e.\"status\" = @f0")
           .And.Contain("FROM \"traffic\".\"campaigns_search\" s");

        b.BuildRanking(Ctx([], null)).Sql.Should().Contain("FROM \"traffic\".\"campaigns\" WHERE 1 = 0");
        var req = new RankedCandidateRequest { SourceTable = "campaigns", KeyColumns = ["id"], SearchTerm = "x", Depth = 5, CteName = "ft_c" };
        b.BuildRankedCandidate(req, Ctx([], null)).Sql.Should().Contain("FROM \"traffic\".\"campaigns\" WHERE 1 = 0");
    }

    private static FullTextSqlContext CampaignKeyContext() => new()
    {
        SourceTable = "campaigns", QuotedSourceTable = "\"campaigns\"", IdColumn = "campaign_id", SearchTerm = "x",
        Groups =
        [
            new() { Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
                    Properties = [ new() { PropertyName = "Body", ColumnName = "body", Weight = FullTextWeightBucket.A } ] },
        ],
        Limit = 10, Offset = 0,
    };

    [Fact]
    public void Single_key_predicate_projection_aliases_key_to_id()
    {
        var sql = new FullTextSqlBuilder(Dialect, Opts)
            .BuildRanking(CampaignKeyContext() with { CandidatePredicateSql = "TRUE" }).Sql;

        sql.Should().Contain("candidates_ids AS (SELECT e.\"campaign_id\" AS id FROM \"campaigns\" e WHERE TRUE)")
           .And.Contain("c.id = s.\"campaign_id\"");
    }

    [Fact]
    public void Single_key_candidate_keys_path_still_joins_on_id()
    {
        var sql = new FullTextSqlBuilder(Dialect, Opts)
            .BuildRanking(CampaignKeyContext() with { CandidateIdsParameterName = "@candidate_ids" }).Sql;

        sql.Should().Contain("SELECT unnest(@candidate_ids) AS id")
           .And.Contain("c.id = s.\"campaign_id\"");
    }

    private static List<FullTextGroup> ContentGroup() =>
    [
        new()
        {
            Name = "content", FullTextConfig = "english", Reindex = ReindexMode.Inline,
            Properties = [ new() { PropertyName = "Name", ColumnName = "name", Weight = FullTextWeightBucket.A } ],
        },
    ];

    [Fact]
    public void Explicit_sort_joins_source_and_orders_by_sort_then_rank_then_key()
    {
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = ContentGroup(), Limit = 10, Offset = 10,
            SortSql = "e.\"name\" ASC",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        // Issue #31: global sort over every match; the LEFT JOIN reads sort values only.
        sql.Should().Contain("FROM candidates cand LEFT JOIN \"products\" e ON e.\"id\" = cand.id")
           .And.Contain("ORDER BY e.\"name\" ASC, cand.rank DESC, cand.id")
           .And.Contain("LIMIT 10 OFFSET 10");
    }

    [Fact]
    public void Explicit_sort_on_composite_key_joins_every_key_column()
    {
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = ContentGroup(), Limit = 10, Offset = 0,
            KeyColumns = ["tenant_id", "id"],
            SortSql = "e.\"name\" DESC",
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("SELECT cand.\"tenant_id\", cand.\"id\" FROM candidates cand")
           .And.NotContain("total_count")
           .And.Contain("ON e.\"tenant_id\" = cand.\"tenant_id\" AND e.\"id\" = cand.\"id\"")
           .And.Contain("ORDER BY e.\"name\" DESC, cand.rank DESC, cand.\"tenant_id\", cand.\"id\"");
    }

    [Fact]
    public void No_sort_keeps_rank_order_without_source_join()
    {
        var ctx = new FullTextSqlContext
        {
            SourceTable = "products", QuotedSourceTable = "\"products\"", IdColumn = "id", SearchTerm = "x",
            Groups = ContentGroup(), Limit = 10, Offset = 0,
        };

        var sql = new FullTextSqlBuilder(Dialect, Opts).BuildRanking(ctx).Sql;

        sql.Should().Contain("FROM candidates ORDER BY rank DESC, id").And.NotContain("LEFT JOIN");
    }
}
