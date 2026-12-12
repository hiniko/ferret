using System.Data.Common;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.Engine.Reindex;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Schema;

/// <summary>
/// Entities outside <c>public</c> with <c>search_path = public</c> on the engine's connection:
/// every read path must schema-qualify the source and side tables or it misses them.
/// </summary>
[Collection("pgvector")]
public class NonDefaultSchemaEndToEndTests
{
    private readonly PgVectorFixture _fx;

    public NonDefaultSchemaEndToEndTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Schema = "traffic", Table = "ns_tags")]
    public sealed class NsTag : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
    }

    [SearchableEntity(Schema = "traffic", Table = "ns_campaigns")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class NsCampaign : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
        [Filterable] public string Status { get; init; } = "";
    }

    [SearchableEntity(Schema = "traffic", Table = "ns_hybrid")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class NsHybrid : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Schema = "traffic", Table = "ns_docs")]
    public sealed class NsDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    private static readonly Guid A = Guid.Parse("00000009-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000009-0000-0000-0000-00000000000b");

    [SkippableFact]
    public async Task Trigram_search_reads_traffic_schema()
    {
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<NsTag, Guid>(session, Query<NsTag>("alpha"));

        r.Items.Select(i => i.Id).Should().Equal(A);
        r.TotalCount.Should().Be(1);
        capture.Statements.Should().Contain(s => s.Contains("\"traffic\".\"ns_tags\""));
    }

    [SkippableFact]
    public async Task FullText_search_without_filter_reads_traffic_sidecar()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<NsCampaign, Guid>(session, Query<NsCampaign>("alpha"));

        r.Items.Select(i => i.Id).Should().Equal(A);
        r.TotalCount.Should().Be(1);
    }

    [SkippableFact]
    public async Task FullText_search_with_filter_reads_traffic_source()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var q = Query<NsCampaign>("alpha") with
        {
            Filter = [new FilterClause { Field = "Status", Operator = FilterOperator.Equals, Value = "live" }],
        };
        var r = await engine.SearchOffsetAsync<NsCampaign, Guid>(session, q);

        r.Items.Select(i => i.Id).Should().Equal(A);
        r.TotalCount.Should().Be(1);
    }

    [SkippableFact]
    public async Task FullText_reindex_writes_traffic_sidecar()
    {
        await SeedAsync();
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("DELETE FROM traffic.ns_campaigns_search");
        var (engine, session) = Engine();

        await engine.ReindexAsync<NsCampaign>(session, "content");

        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM traffic.ns_campaigns_search")).Should().Be(2);
    }

    [SkippableFact]
    public async Task Vector_search_reads_traffic_sidecar()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<NsDoc, Guid>(session, Query<NsDoc>("alpha doc"));

        r.Items.Should().NotBeEmpty();
        r.Items[0].Id.Should().Be(A);
        r.TotalCount.Should().BeNull();
        r.Items.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task Hybrid_search_reads_traffic_sidecars()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<NsHybrid, Guid>(session, Query<NsHybrid>("alpha"));

        r.Items.Select(i => i.Id).Should().Equal(A);
        r.TotalCount.Should().BeNull("hybrid never counts");
    }

    [SkippableFact]
    public async Task MultiSearch_over_traffic_entities()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.MultiSearchAsync(session, q => q
            .Search("alpha")
            .PerEntityLimit(5)
            .Entity<NsTag>(t => new NsTag { Id = t.Id })
            .Entity<NsCampaign>(c => new NsCampaign { Id = c.Id }));

        r.HitsOf<NsTag>().Select(h => h.Id).Should().Equal(A);
        r.HitsOf<NsCampaign>().Select(h => h.Id).Should().Equal(A);
    }

    private static PagedQuery<T, Guid> Query<T>(string term) where T : class =>
        new() { Mode = PaginationMode.Offset, Search = term, Limit = 10, RequestTotalCount = true };

    [SkippableFact]
    public async Task Vector_search_falls_back_to_bare_registry_row()
    {
        await SeedAsync(registry: RegistryRow.Bare);
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<NsDoc, Guid>(session, Query<NsDoc>("alpha doc"));

        r.Items[0].Id.Should().Be(A);
    }

    [SkippableFact]
    public async Task Ferret_tables_honour_FerretSchema()
    {
        await SeedAsync("ferret_meta", RegistryRow.None);
        var (engine, session) = Engine("ferret_meta");

        await engine.ReindexAsync<NsDoc>(session, "content");

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM ferret_meta.ferret_vector_versions WHERE entity = 'traffic.ns_docs'")).Should().Be(1);
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM public.ferret_vector_versions WHERE entity IN ('traffic.ns_docs', 'ns_docs')")).Should().Be(0);

        var r = await engine.SearchOffsetAsync<NsDoc, Guid>(session, Query<NsDoc>("alpha doc"));
        r.Items[0].Id.Should().Be(A);
    }

    private enum RegistryRow { Qualified, Bare, None }

    private (IFerretEngine Engine, DapperSession Session) Engine(string? ferretSchema = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(NsTag).Assembly)
            .WithStatementLogging()
            .UseFerretSchema(ferretSchema ?? "public")
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v => { v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(8)); v.EfSearch = 40; })
            .UseHybridSearch(_ => { }));
        var sp = sc.BuildServiceProvider();
        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString)
        {
            PersistSecurityInfo = true,
            SearchPath = "public",
        };
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }

    private async Task SeedAsync(string ferretSchema = "public", RegistryRow registry = RegistryRow.Qualified)
    {
        var provider = new FakeEmbeddingProvider(8);
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var vo = new VectorOptions();
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();

        var ftSql = new List<string>();
        foreach (var (table, hasName) in new[] { ("ns_campaigns", false), ("ns_hybrid", true) })
        {
            var sidecar = FullTextSidecarNaming.TableName(table, ft);
            var col = FullTextSidecarNaming.ColumnName("content", ft);
            ftSql.Add(FullTextDdlBuilder.CreateSidecarTable(sidecar, "traffic", table, "traffic", "id", "uuid"));
            ftSql.Add(FullTextDdlBuilder.AddGroupColumn(sidecar, "traffic", col));
            ftSql.Add(FullTextDdlBuilder.CreateGroupIndex(sidecar, "traffic", FullTextSidecarNaming.IndexName(sidecar, col), col));
        }

        var vside = VectorSidecarNaming.TableName("ns_docs", vo);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);
        var vidx = VectorSidecarNaming.IndexName(vside, vcol);

        await conn.ExecuteAsync($"""
            DROP SCHEMA IF EXISTS traffic CASCADE;
            DROP SCHEMA IF EXISTS ferret_meta CASCADE;
            CREATE SCHEMA traffic;
            CREATE TABLE traffic.ns_tags (id uuid PRIMARY KEY, name text NOT NULL);
            CREATE TABLE traffic.ns_campaigns (id uuid PRIMARY KEY, name text NOT NULL, body text NOT NULL, status text NOT NULL);
            CREATE TABLE traffic.ns_hybrid (id uuid PRIMARY KEY, name text NOT NULL, body text NOT NULL);
            CREATE TABLE traffic.ns_docs (id uuid PRIMARY KEY, body text NOT NULL);
            {string.Join("\n", ftSql)}
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateVersionRegistry(ferretSchema)}
            DELETE FROM public.ferret_vector_versions WHERE entity IN ('ns_docs', 'traffic.ns_docs');
            {VectorDdlBuilder.CreateSidecarTable(vside, "traffic", "ns_docs", "traffic", "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(vside, "traffic", vcol, provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(vside, "traffic", vidx, vcol, m: 16, efConstruction: 64)}
            {FullTextDdlBuilder.EnsureReindexJobsTable(ferretSchema)}
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            INSERT INTO traffic.ns_tags VALUES ('{A}', 'alpha'), ('{B}', 'omega');
            INSERT INTO traffic.ns_campaigns VALUES ('{A}', 'x', 'alpha', 'live'), ('{B}', 'y', 'omega', 'paused');
            INSERT INTO traffic.ns_hybrid VALUES ('{A}', 'alpha', 'alpha'), ('{B}', 'omega', 'omega');
            INSERT INTO traffic.ns_docs VALUES ('{A}', 'alpha doc'), ('{B}', 'omega doc');
            """);

        foreach (var table in new[] { "ns_campaigns", "ns_hybrid" })
        {
            var sidecar = FullTextSidecarNaming.TableName(table, ft);
            var col = FullTextSidecarNaming.ColumnName("content", ft);
            await conn.ExecuteAsync(
                $"INSERT INTO traffic.\"{sidecar}\" (id, \"{col}\") SELECT id, to_tsvector('simple', body) FROM traffic.{table}");
        }

        var registryTable = VectorDdlBuilder.VersionRegistryTableName(ferretSchema);
        await conn.ExecuteAsync(
            $"DELETE FROM {registryTable} WHERE entity IN ('ns_docs', 'traffic.ns_docs')");
        if (registry != RegistryRow.None)
        {
            await conn.ExecuteAsync(
                $"INSERT INTO {registryTable} (entity, group_name, model, dimensions, column_name, status) " +
                "VALUES (@entity, 'content', @model, @dims, @col, 'active')",
                new
                {
                    entity = registry == RegistryRow.Qualified ? ReindexJobIdentity.For("traffic", "ns_docs") : "ns_docs",
                    model = provider.ModelId, dims = provider.Dimensions, col = vcol,
                });
        }

        foreach (var (id, body) in new[] { (A, "alpha doc"), (B, "omega doc") })
        {
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync(
                $"INSERT INTO traffic.\"{vside}\" (id, \"{vcol}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }
    }
}
