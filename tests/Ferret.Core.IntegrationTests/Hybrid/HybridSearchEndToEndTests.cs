using System.Data.Common;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Embeddings;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Hybrid;

[Collection("pgvector")]
public class HybridSearchEndToEndTests
{
    private readonly PgVectorFixture _fx;

    public HybridSearchEndToEndTests(PgVectorFixture fx) => _fx = fx;

    // Vector property is a STRING; its embedding is derived from the text via FakeEmbeddingProvider.
    // FT matches on Title text; Vector matches on the Body embedding. Both live in group "content".
    [SearchableEntity(Table = "hdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class HDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    // Variant: strict vector confidence threshold so weak (distant) vector matches self-eliminate.
    [SearchableEntity(Table = "hdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    [HybridBackend(SearchBackend.Vector, ConfidenceThreshold = 0.01)]
    public sealed class HDocStrict : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    // Variant: heavy vector weight so a vector-favoured doc climbs the fused order.
    [SearchableEntity(Table = "hdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    [HybridBackend(SearchBackend.Vector, Weight = 10)]
    public sealed class HDocVecBoost : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    // Variant: a filterable column, for filtered hybrid search.
    [SearchableEntity(Table = "hdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class HDocFiltered : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";

        [Filterable]
        public string Category { get; init; } = "";
    }

    [SkippableFact]
    public async Task Hybrid_with_caller_filter_returns_filtered_fused_results()
    {
        var provider = new FakeEmbeddingProvider(8);
        const string term = "reindexing";

        // Every doc matches both arms; only the filter separates them. Limit 2 gives each arm a
        // depth of 10 (limit * CandidateDepth 5), and 12 dropped docs outrank the kept ones in
        // both arms (title repeats the term; body equals it, vector distance 0), so a filter
        // applied after top-k would leave the page empty.
        var drops = Enumerable.Range(1, 12)
            .Select(i => (Id: Guid.NewGuid(), Title: $"reindexing reindexing {i}", Body: term))
            .ToList();
        var keep1 = (Id: Guid.NewGuid(), Title: "reindexing patterns", Body: "reindexing patterns");
        var keep2 = (Id: Guid.NewGuid(), Title: "reindexing strategies", Body: "reindexing strategies");

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, [.. drops, keep1, keep2]);
        await conn.ExecuteAsync("UPDATE hdocs SET category = 'drop' WHERE id = ANY(@ids)",
            new { ids = drops.Select(d => d.Id).ToArray() });

        // Premise: neither arm's unfiltered top 10 holds a kept doc.
        var vec = await provider.EmbedAsync(term, default);
        var qvec = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
        var col = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var topFt = await conn.QueryAsync<Guid>(
            "SELECT id FROM hdocs_search ORDER BY ts_rank_cd(content_tsv, websearch_to_tsquery('english', @term)) DESC LIMIT 10",
            new { term });
        var topVec = await conn.QueryAsync<Guid>(
            $"SELECT id FROM \"{VectorSidecarNaming.TableName("hdocs", new VectorOptions())}\" ORDER BY \"{col}\" <=> @qvec::vector LIMIT 10",
            new { qvec });
        topFt.Concat(topVec).Should().NotContain([keep1.Id, keep2.Id]);

        await using var sp = BuildServices<HDocFiltered>(provider, efSearch: 40);
        var result = await SearchAsync<HDocFiltered>(sp, term, limit: 2,
            [new FilterClause { Field = "Category", Operator = FilterOperator.Equals, Value = "keep" }]);

        result.TotalCount.Should().BeNull("hybrid never counts");
        result.Items.Select(d => d.Id).Should().BeEquivalentTo([keep1.Id, keep2.Id]);
    }

    [SkippableFact]
    public async Task Rrf_consensus_ranks_doc_matched_by_both_backends_first()
    {
        var provider = new FakeEmbeddingProvider(8);
        const string term = "reindexing";

        // 'both' body == term → vector distance 0 → vector rank 1 (unique: vecOnly has a different body).
        // This ensures 'both' wins rank 1 in the vector arm deterministically; vecOnly can only rank ≥2.
        var both    = (Id: Guid.NewGuid(), Title: "reindexing patterns",        Body: term);
        var ftOnly  = (Id: Guid.NewGuid(), Title: "reindexing strategies",       Body: "one two three four five six seven");
        var vecOnly = (Id: Guid.NewGuid(), Title: "completely unrelated heading", Body: "indexing and reindexing documents");

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, new[] { both, ftOnly, vecOnly });

        await using var sp = BuildServices<HDoc>(provider, efSearch: 40);
        var result = await SearchAsync<HDoc>(sp, term, limit: 10);

        result.Items.Should().NotBeEmpty();
        result.Items[0].Id.Should().Be(both.Id,
            "the doc both backends rank highly wins via summed RRF (consensus), ahead of either solo hit");
    }

    [SkippableFact]
    public async Task Ef_search_caps_vector_arm_in_the_fused_query()
    {
        // GATE 2 (non-negotiable): proves the vector CTE inside the FUSED query still runs under
        // SET LOCAL hnsw.ef_search. Paging now floors ef_search at the window the page reads
        // (offset + limit + 1), so a tiny configured ef_search can no longer shrink the fused union
        // below the page; the old row-count gap (ef=1 short, ef=1000 full) is gone by design. The
        // proof moves to the statements themselves: the value that reaches the fused SELECT is the
        // floored one (21, not the configured 1), and a configured value above pgvector's cap is
        // clamped to 1000 on the unscoped arm too (raw, it would make SET LOCAL fail).
        var provider = new FakeEmbeddingProvider(8);

        const int n = 1000;
        var rows = Enumerable.Range(0, n)
            .Select(i => (Id: Guid.NewGuid(),
                          Title: $"zzqxnomatch heading {i}",            // no FT match for the search term
                          Body: $"document number {i} content alpha{i}beta"))
            .ToArray();

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, rows);

        const int limit = 20;
        // Search term has NO full-text match (FT arm empty): the fused union is the vector arm alone.
        var term = rows[500].Body;

        // WhenFiltered: under Always, Auto routing sends this 1000-row table to the exact scan,
        // which ef_search does not bound; the gate needs the unscoped HNSW path.
        await using var spLow  = BuildServices<HDoc>(provider, efSearch: 1, SourceScoping.WhenFiltered);
        await using var spHigh = BuildServices<HDoc>(provider, efSearch: 5000, SourceScoping.WhenFiltered);

        using var captureLow = new NpgsqlCommandCapture();
        var low = await SearchAsync<HDoc>(spLow, term, limit);
        using var captureHigh = new NpgsqlCommandCapture();
        var high = await SearchAsync<HDoc>(spHigh, term, limit);

        low.Items.Should().HaveCount(limit);
        high.Items.Should().HaveCount(limit);
        captureLow.Texts.Should().Contain(t => t.Contains("SET LOCAL hnsw.ef_search = 21;"),
            "the configured ef_search=1 is floored at offset + limit + 1 and reaches the fused SELECT");
        captureHigh.Texts.Should().Contain(t => t.Contains("SET LOCAL hnsw.ef_search = 1000;"),
            "an over-cap ef_search is clamped to pgvector's maximum on the unscoped arm");

        // The SET LOCAL goes out before the fused SELECT, in the same capture.
        var texts = captureLow.Texts;
        var setAt = texts.ToList().FindIndex(t => t.Contains("SET LOCAL hnsw.ef_search = 21;"));
        var fusedAt = texts.ToList().FindIndex(t => t.Contains("fused AS"));
        setAt.Should().BeGreaterThanOrEqualTo(0);
        fusedAt.Should().BeGreaterThan(setAt, "the setting precedes the fused SELECT it governs");

        // And the vector CTE inside that statement runs through the HNSW index: plan the captured
        // fused SELECT under the same SET LOCAL.
        var fusedSql = texts[fusedAt];
        var qvec = "[" + string.Join(",", (await provider.EmbedAsync(term, default))
            .Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
        var sidecar = VectorSidecarNaming.TableName("hdocs", new VectorOptions());
        var col = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var hnswIndex = VectorSidecarNaming.IndexName(sidecar, col);
        await using var tx = await conn.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SET LOCAL hnsw.ef_search = 21", conn, tx))
            await set.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT JSON) " + fusedSql, conn, tx);
        explain.Parameters.AddWithValue("q", term);
        explain.Parameters.AddWithValue("qvec", qvec);
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        plan.Should().Contain($"\"Index Name\": \"{hnswIndex}\"",
            "the vector CTE inside the fused query is served by the HNSW index");
    }

    [SkippableFact]
    public async Task Hybrid_ignores_RequestTotalCount()
    {
        var provider = new FakeEmbeddingProvider(8);
        await SeedMatchingAsync(provider, 4);
        await using var sp = BuildServices<HDoc>(provider, efSearch: 40);

        var result = await SearchAsync<HDoc>(sp, "reindexing", limit: 2, requestTotalCount: true);

        result.TotalCount.Should().BeNull();
        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeTrue();
    }

    [SkippableFact]
    public async Task Hybrid_exact_last_page_has_no_more()
    {
        var provider = new FakeEmbeddingProvider(8);
        await SeedMatchingAsync(provider, 4);
        await using var sp = BuildServices<HDoc>(provider, efSearch: 40);

        var result = await SearchAsync<HDoc>(sp, "reindexing", limit: 2, page: 2);

        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeFalse();
    }

    [SkippableFact]
    public async Task Hybrid_past_end_embeds_once()
    {
        var counting = new CountingEmbeddingProvider(new FakeEmbeddingProvider(8));
        await SeedMatchingAsync(new FakeEmbeddingProvider(8), 4);
        await using var sp = BuildServices<HDoc>(counting, efSearch: 40);

        var result = await SearchAsync<HDoc>(sp, "reindexing", limit: 2, page: 9);

        result.Items.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
        result.TotalCount.Should().BeNull();
        counting.Calls.Should().Be(1);
    }

    [SkippableTheory]
    [InlineData(SourceScoping.WhenFiltered)]
    [InlineData(SourceScoping.Always)]
    public async Task Fused_pages_walk_every_row_once_and_has_more_ends_on_the_last_page(SourceScoping scoping)
    {
        var provider = new FakeEmbeddingProvider(8);
        const int rows = 12, limit = 5;
        await SeedMatchingAsync(provider, rows);
        await using var sp = BuildServices<HDoc>(provider, efSearch: 40, scoping);

        var seen = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await SearchAsync<HDoc>(sp, "reindexing", limit, page: page);
            seen.AddRange(result.Items.Select(d => d.Id));
            result.HasMore.Should().Be(page < 3, "only the last page within the candidate depth ends HasMore");
        }

        seen.Should().HaveCount(rows);
        seen.Should().OnlyHaveUniqueItems("a page boundary never drops or repeats a row");
    }

    private async Task SeedMatchingAsync(FakeEmbeddingProvider provider, int count)
    {
        // Every row matches the full-text arm and has its own embedding, so both arms rank them all.
        var rows = Enumerable.Range(0, count)
            .Select(i => (Id: Guid.NewGuid(), Title: $"reindexing patterns {i}", Body: $"distinct body number {i}"))
            .ToList();
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, rows);
    }

    private sealed class CountingEmbeddingProvider(IEmbeddingProvider inner) : IEmbeddingProvider
    {
        public int Calls;
        public int Dimensions => inner.Dimensions;
        public string ModelId => inner.ModelId;
        public Task<float[]> EmbedAsync(string text, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return inner.EmbedAsync(text, ct);
        }
    }

    [SkippableFact]
    public async Task Strict_confidence_threshold_drops_weak_vector_match()
    {
        var provider = new FakeEmbeddingProvider(8);
        const string term = "reindexing";

        // ftOnly: FT match on title, body far from the query embedding.
        // vecOnly: NO FT match, body also far from the query (distance > 0.01 threshold).
        // With the strict 0.01 vector threshold the vector arm drops vecOnly's distant body, and
        // since it also has no FT match it vanishes from the fused result. ftOnly survives via FT.
        var ftOnly  = (Id: Guid.NewGuid(), Title: "reindexing strategies",        Body: "one two three four five six seven");
        var vecOnly = (Id: Guid.NewGuid(), Title: "completely unrelated heading", Body: "alpha bravo charlie delta echo foxtrot");

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, new[] { ftOnly, vecOnly });

        await using var sp = BuildServices<HDocStrict>(provider, efSearch: 40);
        var result = await SearchAsync<HDocStrict>(sp, term, limit: 10);

        result.Items.Select(x => x.Id).Should().Contain(ftOnly.Id,
            "the full-text match still surfaces despite the strict vector threshold");
        result.Items.Select(x => x.Id).Should().NotContain(vecOnly.Id,
            "a doc that only matches the vector arm weakly (distance above the threshold) self-eliminates");
    }

    [SkippableFact]
    public async Task Vector_weight_lifts_a_vector_favoured_doc()
    {
        var provider = new FakeEmbeddingProvider(8);
        const string term = "reindexing";

        // Each doc participates in exactly ONE arm so the arms are cleanly separated:
        //   vecDoc: body == term (vector rank 1), title has no FT match, NO vector row omitted -> vector-only.
        //   ftDoc : title has the term (FT rank 1), NO embedding (vector row omitted) -> full-text-only.
        // Equal weights (HDoc): vecDoc=1/(k+1), ftDoc=1/(k+1) -> tie. Vector Weight=10 (HDocVecBoost):
        // vecDoc=10/(k+1) strictly dominates ftDoc=1/(k+1), so vecDoc must rank first only when boosted.
        var vecDoc = (Id: Guid.NewGuid(), Title: "completely unrelated heading", Body: term,                  Embed: true);
        var ftDoc  = (Id: Guid.NewGuid(), Title: "reindexing strategies",        Body: "no embedding present", Embed: false);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, new[] { vecDoc, ftDoc });

        await using var spBoost = BuildServices<HDocVecBoost>(provider, efSearch: 40);
        var boosted = await SearchAsync<HDocVecBoost>(spBoost, term, limit: 10);

        boosted.Items.Should().HaveCount(2);
        boosted.Items[0].Id.Should().Be(vecDoc.Id,
            "vector Weight=10 makes the vector-only doc's RRF contribution (10/(k+1)) dominate the full-text-only doc (1/(k+1))");
    }

    private static ServiceProvider BuildServices<T>(
        IEmbeddingProvider provider, int efSearch, SourceScoping scoping = SourceScoping.Always)
        where T : class
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(T).Assembly)
            .UseSourceScoping(scoping)
            .UseFullTextSearch(ft => ft.DefaultConfig = "english")
            .UseVectorSearch(v => { v.UseEmbeddingProvider(_ => provider); v.EfSearch = efSearch; })
            .UseHybridSearch(_ => { }));
        return sc.BuildServiceProvider();
    }

    private async Task<OffsetResult<T>> SearchAsync<T>(
        ServiceProvider sp, string term, int limit, IReadOnlyList<FilterClause>? filter = null,
        int page = 1, bool requestTotalCount = false)
        where T : class
    {
        var engine = sp.GetRequiredService<IFerretEngine>();
        var dialect = sp.GetRequiredService<ISqlDialect>();
        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialect);
        return await engine.SearchOffsetAsync<T, Guid>(session,
            new PagedQuery<T, Guid>
            {
                Mode = PaginationMode.Offset, Search = term, Limit = limit, Page = page,
                RequestTotalCount = requestTotalCount, Filter = filter ?? [],
            });
    }

    private static Task SeedAsync(
        NpgsqlConnection conn,
        FakeEmbeddingProvider provider,
        IReadOnlyList<(Guid Id, string Title, string Body)> rows) =>
        SeedAsync(conn, provider, rows.Select(r => (r.Id, r.Title, r.Body, Embed: true)).ToList());

    private static async Task SeedAsync(
        NpgsqlConnection conn,
        FakeEmbeddingProvider provider,
        IReadOnlyList<(Guid Id, string Title, string Body, bool Embed)> rows)
    {
        var sidecar = VectorSidecarNaming.TableName("hdocs", new VectorOptions());
        var col     = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx     = VectorSidecarNaming.IndexName(sidecar, col);

        // Base table + FT sidecar (content_tsv from title) + trigger, hand-written per the FullText template.
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS hdocs_search CASCADE;
            DROP TABLE IF EXISTS hdocs CASCADE;
            CREATE TABLE hdocs (id uuid PRIMARY KEY, title text NOT NULL, body text NOT NULL, category text NOT NULL DEFAULT 'keep');

            CREATE TABLE hdocs_search (
                id uuid PRIMARY KEY REFERENCES hdocs(id) ON DELETE CASCADE,
                content_tsv tsvector,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX ix_hdocs_search_content_tsv_gin ON hdocs_search USING gin (content_tsv);

            CREATE OR REPLACE FUNCTION hdocs_search_sync() RETURNS trigger AS $$
            BEGIN
                INSERT INTO hdocs_search (id, content_tsv, updated_at)
                VALUES (NEW.id,
                    setweight(to_tsvector('english', coalesce(NEW.title, '')), 'A'),
                    now())
                ON CONFLICT (id) DO UPDATE
                SET content_tsv = EXCLUDED.content_tsv, updated_at = now();
                RETURN NEW;
            END $$ LANGUAGE plpgsql;

            CREATE TRIGGER hdocs_search_sync_t
                AFTER INSERT OR UPDATE OF title ON hdocs
                FOR EACH ROW EXECUTE FUNCTION hdocs_search_sync();

            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "hdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            """);

        await conn.ExecuteAsync(
            "DELETE FROM ferret_vector_versions WHERE entity = @entity AND group_name = @group AND status = 'active'; " +
            "INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) " +
            "VALUES (@entity, @group, @model, @dims, @col, 'active')",
            new { entity = "hdocs", group = "content", model = "fake", dims = provider.Dimensions, col });

        foreach (var (id, title, body, embed) in rows)
        {
            await conn.ExecuteAsync(
                "INSERT INTO hdocs (id, title, body) VALUES (@id, @title, @body);",
                new { id, title, body });
            if (!embed) continue;
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync(
                $"INSERT INTO \"{sidecar}\" (id, \"{col}\") VALUES (@id, @vec::vector);",
                new { id, vec = lit });
        }
    }
}
