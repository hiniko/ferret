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
        public Guid TenantId { get; init; }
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

    private static readonly Guid KeyedId = Guid.Parse("0000000c-0000-0000-0000-00000000000c");

    [SkippableFact]
    public async Task FullText_offset_totals_and_pages_are_tenant_only()
    {
        await SeedAsync();
        var (engine, session) = Engine(RlsHarness.TenantA);
        await using var _ = session;

        var page0 = await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report") with { Limit = 2 });
        var page1 = await engine.SearchOffsetAsync<ScopeDoc, Guid>(session, Query<ScopeDoc>("report") with { Limit = 2, Page = 1 });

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

        var r = await engine.SearchOffsetAsync<ScopeVDoc, Guid>(session, Query<ScopeVDoc>("report"));

        r.TotalCount.Should().Be(3);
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

    [SkippableFact]
    public async Task FullText_candidate_keys_search_works_when_key_column_is_not_id()
    {
        await SeedAsync();
        var (engine, session) = OwnerEngine();
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<ScopeKeyed, Guid>(session,
            Query<ScopeKeyed>("launch") with { CandidateKeys = [KeyedId] });

        r.Items.Select(i => i.CampaignId).Should().Equal(KeyedId);
    }

    private static PagedQuery<T, Guid> Query<T>(string term) where T : class =>
        new() { Mode = PaginationMode.Offset, Search = term, Limit = 10 };

    private (IFerretEngine Engine, DapperSession Session) Engine(
        Guid tenant, SourceScoping scoping = SourceScoping.Always) =>
        Build(scoping, RlsHarness.TenantConnection(_fx.ConnectionString, tenant));

    private (IFerretEngine Engine, DapperSession Session) OwnerEngine() =>
        Build(SourceScoping.Always, _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)));

    private static (IFerretEngine Engine, DapperSession Session) Build(
        SourceScoping scoping, Func<CancellationToken, Task<DbConnection>> connections)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(ScopeDoc).Assembly)
            .WithStatementLogging()
            .UseSourceScoping(scoping)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v => v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(8))));
        var sp = sc.BuildServiceProvider();
        return (sp.GetRequiredService<IFerretEngine>(), new DapperSession(connections, sp.GetRequiredService<ISqlDialect>()));
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var vo = new VectorOptions();
        var provider = new FakeEmbeddingProvider(8);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);
        var docsSide = FullTextSidecarNaming.TableName("scope_docs", ft);
        var keyedSide = FullTextSidecarNaming.TableName("scope_keyed", ft);
        var vside = VectorSidecarNaming.TableName("scope_vdocs", vo);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS scope_docs, scope_tags, scope_vdocs, scope_keyed CASCADE;
            DROP TABLE IF EXISTS "{docsSide}", "{keyedSide}", "{vside}" CASCADE;
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE TABLE scope_docs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_tags (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_vdocs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE scope_keyed (campaign_id uuid PRIMARY KEY, body text NOT NULL);
            {FullTextDdlBuilder.CreateSidecarTable(docsSide, null, "scope_docs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(docsSide, null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(keyedSide, null, "scope_keyed", null, "campaign_id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(keyedSide, null, ftCol)}
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(vside, null, "scope_vdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(vside, null, vcol, provider.Dimensions)}
            DELETE FROM ferret_vector_versions WHERE entity = 'scope_vdocs';
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status)
                VALUES ('scope_vdocs', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active');
            INSERT INTO scope_keyed VALUES ('{KeyedId}', 'spring launch');
            """);

        // Tenant A: 3 "report" rows (+ a non-matching memo for full-text/trigram); tenant B: 5.
        var rows = new List<(Guid Id, Guid Tenant, string Body)>();
        for (var i = 1; i <= 3; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantA, $"alpha report {i}"));
        for (var i = 1; i <= 5; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantB, $"beta report {i}"));
        foreach (var table in new[] { "scope_docs", "scope_tags", "scope_vdocs" })
            foreach (var (id, tenant, body) in rows)
                await conn.ExecuteAsync($"INSERT INTO {table} VALUES (@id, @tenant, @body)", new { id, tenant, body });
        await conn.ExecuteAsync(
            "INSERT INTO scope_docs VALUES (@id, @t, 'alpha memo'); INSERT INTO scope_tags VALUES (@id, @t, 'alpha memo');",
            new { id = Guid.NewGuid(), t = RlsHarness.TenantA });

        await conn.ExecuteAsync($"""
            INSERT INTO "{docsSide}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM scope_docs;
            INSERT INTO "{keyedSide}" (campaign_id, "{ftCol}") SELECT campaign_id, to_tsvector('simple', body) FROM scope_keyed;
            """);
        foreach (var (id, _, body) in rows)
        {
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync($"INSERT INTO \"{vside}\" (id, \"{vcol}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }

        foreach (var table in new[] { "scope_docs", "scope_tags", "scope_vdocs" })
            await RlsHarness.EnableAsync(conn, table);
        await RlsHarness.GrantAsync(conn, "public");
    }
}
