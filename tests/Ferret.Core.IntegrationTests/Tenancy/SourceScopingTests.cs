using System.Data.Common;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Tenancy;

/// <summary>
/// WP3: full-text and vector search resolve candidates through the source table, so RLS on
/// the source bounds totals and pages even though the side tables carry no tenant column.
/// Tenant A has 3 rows matching "report", tenant B has 5.
/// </summary>
[Collection("pgvector")]
public class SourceScopingTests
{
    private readonly PgVectorFixture _fx;

    public SourceScopingTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "scope_docs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class ScopeDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "scope_tags")]
    public sealed class ScopeTag : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "scope_vdocs")]
    public sealed class ScopeVDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "scope_keyed", KeyProperty = nameof(CampaignId))]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class ScopeKeyed
    {
        public Guid CampaignId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    // Hybrid: trigram (Title) + full-text (Body).
    [SearchableEntity(Table = "scope_hybrid")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class ScopeHybrid : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public Guid TenantId { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    // Hybrid: full-text (Title) + vector (Body).
    [SearchableEntity(Table = "scope_hvdocs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class ScopeHybridVec : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    private static readonly Guid KeyedId = Guid.Parse("0000000c-0000-0000-0000-00000000000c");

    [SkippableFact]
    public async Task FullText_offset_totals_and_pages_are_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var page0 = await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report") with { Limit = 2 });
        var page1 = await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report") with { Limit = 2, Page = 2 });

        page0.Items.Should().HaveCount(2).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        page0.TotalCount.Should().Be(3);
        page1.Items.Should().ContainSingle().Which.TenantId.Should().Be(RlsHarness.TenantA);
    }

    [SkippableFact]
    public async Task FullText_search_cursor_is_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var seen = new List<ScopeDoc>();
        string? cursor = null;
        do
        {
            var page = await engine.SearchCursorAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report") with
            {
                Mode = PaginationMode.Cursor,
                Limit = 2,
                Cursor = cursor,
            });
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        seen.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        seen.Select(d => d.Id).Should().OnlyHaveUniqueItems();
    }

    [SkippableFact]
    public async Task Vector_offset_totals_and_pages_are_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        // Limit 3: unscoped the arm sees all 8 rows (HasMore true); scoped only the tenant's 3.
        var r = await engine.SearchOffsetAsync<ScopeVDoc, Guid>(session, Query<ScopeVDoc>("report") with { Limit = 3 });

        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeFalse("scoping keeps tenant B's rows out of the candidate set");
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
    }

    [SkippableFact]
    public async Task Trigram_offset_is_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeTag, Guid>(session, Query<ScopeTag>("report"));

        r.TotalCount.Should().Be(3);
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
    }

    [SkippableFact]
    public async Task WhenFiltered_without_filter_is_the_unscoped_fast_path()
    {
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = Engine(RlsHarness.TenantA, SourceScoping.WhenFiltered);
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report"));

        // The documented trade-off: no source join, so RLS on the source cannot bound the total.
        r.TotalCount.Should().Be(8);
        capture.Statements.Should().Contain(s => s.Contains("scope_docs_search"))
            .Which.Should().NotContain("candidates_ids");
    }

    [SkippableFact]
    public async Task Always_ranking_statement_joins_the_source_table()
    {
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report"));

        capture.Statements.Should().Contain(s => s.Contains("scope_docs_search"))
            .Which.Should().Contain("candidates_ids AS (SELECT e.\"id\" AS id FROM \"scope_docs\" e WHERE TRUE)");
    }

    [SkippableFact]
    public async Task FullText_scoped_search_works_when_key_column_is_not_id()
    {
        await SeedAsync();
        var (engine, session) = OwnerEngine();
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeKeyed, Guid>(session, Query<ScopeKeyed>("launch"));

        r.Items.Select(i => i.CampaignId).Should().Equal(KeyedId);
    }

    [SkippableTheory]
    [InlineData(SourceScoping.Always)]       // predicate + key array: candidates_ids from the source
    [InlineData(SourceScoping.WhenFiltered)] // key array only: unnest(@candidate_ids) AS id
    public async Task FullText_candidate_keys_search_works_when_key_column_is_not_id(SourceScoping scoping)
    {
        await SeedAsync();
        var (engine, session) = OwnerEngine(scoping);
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeKeyed, Guid>(session,
            Query<ScopeKeyed>("launch") with { CandidateKeys = [KeyedId] });

        r.Items.Select(i => i.CampaignId).Should().Equal(KeyedId);
    }

    [SkippableFact]
    public async Task Hybrid_pages_are_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var page0 = await engine.SearchOffsetAsync<ScopeHybrid, Guid>(session, Query<ScopeHybrid>("report") with { Limit = 2 });
        var page1 = await engine.SearchOffsetAsync<ScopeHybrid, Guid>(session, Query<ScopeHybrid>("report") with { Limit = 2, Page = 2 });

        page0.TotalCount.Should().BeNull("hybrid never counts");
        page0.HasMore.Should().BeTrue();
        page0.Items.Should().HaveCount(2).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        page1.Items.Should().ContainSingle().Which.TenantId.Should().Be(RlsHarness.TenantA);
        page1.HasMore.Should().BeFalse();

        var exact = await engine.SearchOffsetAsync<ScopeHybrid, Guid>(session, Query<ScopeHybrid>("report") with { Limit = 3 });
        exact.HasMore.Should().BeFalse("scoping keeps tenant B's rows out of the fused set");
        exact.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);

        // Contrast: unscoped, the full-text arm sees tenant B's side-table rows.
        var (unscopedEngine, unscopedSession) = Engine(RlsHarness.TenantA, SourceScoping.WhenFiltered);
        await using (unscopedSession)
            (await unscopedEngine.SearchOffsetAsync<ScopeHybrid, Guid>(unscopedSession, Query<ScopeHybrid>("report") with { Limit = 3 }))
                .HasMore.Should().BeTrue("the arms see all 8 rows, not just the tenant's 3");
    }

    [SkippableFact]
    public async Task Hybrid_with_vector_is_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        // Limit 3: unscoped the arms see all 8 rows (HasMore true, below); scoped only the tenant's 3.
        var r = await engine.SearchOffsetAsync<ScopeHybridVec, Guid>(session, Query<ScopeHybridVec>("report") with { Limit = 3 });

        r.TotalCount.Should().BeNull("hybrid never counts");
        r.HasMore.Should().BeFalse("scoping keeps tenant B's rows out of the fused set");
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);

        var (unscopedEngine, unscopedSession) = Engine(RlsHarness.TenantA, SourceScoping.WhenFiltered);
        await using (unscopedSession)
            (await unscopedEngine.SearchOffsetAsync<ScopeHybridVec, Guid>(unscopedSession, Query<ScopeHybridVec>("report") with { Limit = 3 }))
                .HasMore.Should().BeTrue("the arms see all 8 rows, not just the tenant's 3");
    }

    [SkippableFact]
    public async Task MultiSearch_top_k_is_filled_from_the_tenant()
    {
        // Tenant B's 5 "beta report report" rows outrank tenant A's on full-text; a top-k taken
        // before the source join would be all tenant B and leave the group empty.
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var r = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(2)
            .Entity<ScopeDoc>(d => new ScopeDoc { TenantId = d.TenantId })
            .Entity<ScopeTag>(t => new ScopeTag { TenantId = t.TenantId }));

        r.HitsOf<ScopeDoc>().Should().HaveCount(2).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        r.HitsOf<ScopeTag>().Should().HaveCount(2).And.OnlyContain(t => t.TenantId == RlsHarness.TenantA);

        // Contrast: unscoped, the full-text top-k is all tenant B, which RLS then drops.
        var (unscopedEngine, unscopedSession) = Engine(RlsHarness.TenantA, SourceScoping.WhenFiltered);
        await using (unscopedSession)
            (await unscopedEngine.MultiSearchAsync(unscopedSession, q => q
                .Search("report").PerEntityLimit(2).Entity<ScopeDoc>(d => new ScopeDoc { TenantId = d.TenantId })))
                .HitsOf<ScopeDoc>().Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Hybrid_caller_filter_reaches_the_trigram_arm()
    {
        // Owner connection: no RLS, so only the filter keeps tenant B out of either arm.
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = OwnerEngine();
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeHybrid, Guid>(session, Query<ScopeHybrid>("report") with
        {
            Filter = [new FilterClause { Field = "TenantId", Operator = FilterOperator.Equals, Value = RlsHarness.TenantA.ToString() }],
        });

        r.TotalCount.Should().BeNull("hybrid never counts");
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        capture.Statements.Should().Contain(s => s.Contains("trgm_c AS (WITH candidates AS ("));
    }

    [SkippableFact]
    public async Task MultiSearch_full_text_arm_filter_restricts_before_top_k()
    {
        // Owner connection: no RLS. Tenant B outranks tenant A on full-text, so only a filter
        // inside the candidates_ids CTE (before PerEntityLimit) can fill the group.
        await SeedAsync();
        var (engine, session) = OwnerEngine();
        await using var _ = session;

        var r = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(2)
            .Entity<ScopeDoc>(d => new ScopeDoc { TenantId = d.TenantId },
                o => o.Filter(new FilterClause
                {
                    Field = "TenantId", Operator = FilterOperator.Equals, Value = RlsHarness.TenantA.ToString(),
                })));

        r.HitsOf<ScopeDoc>().Should().HaveCount(2).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
    }

    [SkippableFact]
    public async Task Vector_search_under_rls_still_uses_hnsw()
    {
        await SeedAsync();
        var plan = await ExplainUnderRlsAsync<ScopeVDoc>("scope_vdocs", "'filler ' || g");

        plan.Should().Contain($"Index Scan using {HnswIndex("scope_vdocs")}")
            .And.Contain("current_setting('app.tenant_id'", "the RLS policy is part of the plan");
    }

    [SkippableFact]
    public async Task Hybrid_vector_arm_under_rls_still_uses_hnsw()
    {
        await SeedAsync();
        var plan = await ExplainUnderRlsAsync<ScopeHybridVec>("scope_hvdocs", "'filler', 'filler ' || g");

        plan.Should().Contain($"Index Scan using {HnswIndex("scope_hvdocs")}")
            .And.Contain("current_setting('app.tenant_id'", "the RLS policy is part of the plan");
    }

    /// <summary>
    /// Grows <paramref name="table"/> to a size where the planner prefers HNSW, runs an
    /// AlwaysIndex search as tenant A, then EXPLAINs the captured ranking statement on a tenant
    /// connection so the RLS policy is part of the plan.
    /// </summary>
    /// <param name="table">Source table (<c>id, tenant_id, …</c>) with a <c>content</c> vector group.</param>
    /// <param name="fillerColumns">SQL for the columns after <c>id, tenant_id</c> of a filler row
    /// (generated by <c>generate_series(1, 2000) g</c>); the last must be the body.</param>
    private async Task<string> ExplainUnderRlsAsync<T>(string table, string fillerColumns) where T : class
    {
        const string term = "report";
        var vo = new VectorOptions();
        var vside = VectorSidecarNaming.TableName(table, vo);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);

        await using (var owner = new NpgsqlConnection(_fx.ConnectionString))
        {
            await owner.OpenAsync();
            await owner.ExecuteAsync($"""
                INSERT INTO {table}
                SELECT gen_random_uuid(), CASE WHEN g % 2 = 0 THEN '{RlsHarness.TenantA}'::uuid ELSE '{RlsHarness.TenantB}'::uuid END,
                       {fillerColumns}
                FROM generate_series(1, 2000) g;
                INSERT INTO "{vside}" (id, "{vcol}")
                SELECT b.id, (SELECT array_agg(random() + 0 * length(b.body) * d)::vector(8) FROM generate_series(1, 8) d)
                FROM {table} b WHERE b.body LIKE 'filler%';
                {VectorDdlBuilder.CreateGroupIndex(vside, null, HnswIndex(table), vcol, m: 16, efConstruction: 64)}
                ANALYZE {table};
                ANALYZE "{vside}";
                """, commandTimeout: 60);
        }

        using var capture = new StatementCapture();
        var (engine, session) = Engine(RlsHarness.TenantA, configureVector: v => v.FilterStrategy = VectorFilterStrategy.AlwaysIndex);
        await using (session)
            await engine.SearchOffsetAsync<T, Guid>(session, Query<T>(term));
        var ranking = capture.Statements.Should().ContainSingle(s => s.Contains($"\"{vside}\"")).Subject;

        var vec = await new FakeEmbeddingProvider(8).EmbedAsync(term, default);
        var qvec = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
        await using var tenant = (NpgsqlConnection)await RlsHarness.TenantConnection(_fx.ConnectionString, RlsHarness.TenantA)(default);
        var rows = await tenant.QueryAsync<string>("EXPLAIN (FORMAT TEXT) " + ranking, new { qvec, q = term });
        return string.Join("\n", rows);
    }

    private static string HnswIndex(string table)
    {
        var vo = new VectorOptions();
        return VectorSidecarNaming.IndexName(
            VectorSidecarNaming.TableName(table, vo), VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion));
    }

    private static PagedQuery<T, Guid> Query<T>(string term) where T : class =>
        new() { Mode = PaginationMode.Offset, Search = term, Limit = 10, RequestTotalCount = true };

    private (IFerretEngine Engine, DapperSession Session) Engine(
        Guid tenant, SourceScoping scoping = SourceScoping.Always, Action<VectorOptions>? configureVector = null) =>
        Build(scoping, RlsHarness.TenantConnection(_fx.ConnectionString, tenant), configureVector);

    private (IFerretEngine Engine, DapperSession Session) OwnerEngine(SourceScoping scoping = SourceScoping.Always) =>
        Build(scoping, _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)));

    private static (IFerretEngine Engine, DapperSession Session) Build(
        SourceScoping scoping, Func<CancellationToken, Task<DbConnection>> connections,
        Action<VectorOptions>? configureVector = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(ScopeDoc).Assembly)
            .WithStatementLogging()
            .UseSourceScoping(scoping)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v =>
            {
                v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(8));
                configureVector?.Invoke(v);
            })
            .UseHybridSearch(_ => { }));
        var sp = sc.BuildServiceProvider();
        return (sp.GetRequiredService<IFerretEngine>(), new DapperSession(connections, sp.GetRequiredService<ISqlDialect>()));
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var vo = new VectorOptions();
        var provider = new FakeEmbeddingProvider(8);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);
        string Ft(string table) => FullTextSidecarNaming.TableName(table, ft);
        string Vec(string table) => VectorSidecarNaming.TableName(table, vo);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS scope_docs, scope_tags, scope_vdocs, scope_keyed, scope_hybrid, scope_hvdocs CASCADE;
            DROP TABLE IF EXISTS "{Ft("scope_docs")}", "{Ft("scope_keyed")}", "{Ft("scope_hybrid")}", "{Ft("scope_hvdocs")}",
                "{Vec("scope_vdocs")}", "{Vec("scope_hvdocs")}" CASCADE;
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE TABLE scope_docs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_tags (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_vdocs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_keyed (campaign_id uuid PRIMARY KEY, body text NOT NULL);
            CREATE TABLE scope_hybrid (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, title text NOT NULL, body text NOT NULL);
            CREATE TABLE scope_hvdocs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, title text NOT NULL, body text NOT NULL);
            {FullTextDdlBuilder.CreateSidecarTable(Ft("scope_docs"), null, "scope_docs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Ft("scope_docs"), null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(Ft("scope_keyed"), null, "scope_keyed", null, "campaign_id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Ft("scope_keyed"), null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(Ft("scope_hybrid"), null, "scope_hybrid", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Ft("scope_hybrid"), null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(Ft("scope_hvdocs"), null, "scope_hvdocs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Ft("scope_hvdocs"), null, ftCol)}
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(Vec("scope_vdocs"), null, "scope_vdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(Vec("scope_vdocs"), null, vcol, provider.Dimensions)}
            {VectorDdlBuilder.CreateSidecarTable(Vec("scope_hvdocs"), null, "scope_hvdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(Vec("scope_hvdocs"), null, vcol, provider.Dimensions)}
            DELETE FROM ferret_vector_versions WHERE entity IN ('public.scope_vdocs', 'public.scope_hvdocs');
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) VALUES
                ('public.scope_vdocs', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active'),
                ('public.scope_hvdocs', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active');
            INSERT INTO scope_keyed VALUES ('{KeyedId}', 'spring launch');
            """);

        // Tenant A: 3 "report" rows (+ a non-matching memo for full-text/trigram); tenant B: 5,
        // each mentioning "report" twice so they outrank tenant A's on full-text.
        var rows = new List<(Guid Id, Guid Tenant, string Body)>();
        for (var i = 1; i <= 3; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantA, $"alpha report {i}"));
        for (var i = 1; i <= 5; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantB, $"beta report report {i}"));
        foreach (var (id, tenant, body) in rows)
        {
            foreach (var table in new[] { "scope_docs", "scope_tags", "scope_vdocs" })
                await conn.ExecuteAsync($"INSERT INTO {table} VALUES (@id, @tenant, @body)", new { id, tenant, body });
            foreach (var table in new[] { "scope_hybrid", "scope_hvdocs" })
                await conn.ExecuteAsync($"INSERT INTO {table} VALUES (@id, @tenant, @body, @body)", new { id, tenant, body });
        }
        await conn.ExecuteAsync(
            "INSERT INTO scope_docs VALUES (@id, @t, 'alpha memo'); INSERT INTO scope_tags VALUES (@id, @t, 'alpha memo');",
            new { id = Guid.NewGuid(), t = RlsHarness.TenantA });

        await conn.ExecuteAsync($"""
            INSERT INTO "{Ft("scope_docs")}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM scope_docs;
            INSERT INTO "{Ft("scope_keyed")}" (campaign_id, "{ftCol}") SELECT campaign_id, to_tsvector('simple', body) FROM scope_keyed;
            INSERT INTO "{Ft("scope_hybrid")}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM scope_hybrid;
            INSERT INTO "{Ft("scope_hvdocs")}" (id, "{ftCol}") SELECT id, to_tsvector('simple', title) FROM scope_hvdocs;
            """);
        foreach (var (id, _, body) in rows)
        {
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            foreach (var table in new[] { "scope_vdocs", "scope_hvdocs" })
                await conn.ExecuteAsync($"INSERT INTO \"{Vec(table)}\" (id, \"{vcol}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }

        foreach (var table in new[] { "scope_docs", "scope_tags", "scope_vdocs", "scope_hybrid", "scope_hvdocs" })
            await RlsHarness.EnableAsync(conn, table);
        await RlsHarness.GrantAsync(conn, "public");
    }
}
