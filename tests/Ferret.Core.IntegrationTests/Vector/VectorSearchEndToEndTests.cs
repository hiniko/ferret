using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Vector;

[Collection("pgvector")]
public class VectorSearchEndToEndTests
{
    private readonly PgVectorFixture _fx;

    public VectorSearchEndToEndTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "vdocs")]
    public sealed class VDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }

    [SkippableFact]
    public async Task Search_returns_nearest_neighbour_first()
    {
        var provider = new FakeEmbeddingProvider(8);

        var sentences = new[]
        {
            "The quick brown fox jumps over the lazy dog",
            "A stitch in time saves nine",
            "All that glitters is not gold",
            "To be or not to be that is the question",
            "Knowledge is power and power corrupts",
        };

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, sentences);

        await using var sp = BuildServices(provider, efSearch: 40);
        var engine = sp.GetRequiredService<IFerretEngine>();
        var dialect = sp.GetRequiredService<ISqlDialect>();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialect);

        var target = sentences[2];
        var result = await engine.SearchOffsetAsync<VDoc, Guid>(session,
            new PagedQuery<VDoc, Guid> { Mode = PaginationMode.Offset, Search = target, Limit = 10 });

        result.Items.Should().NotBeEmpty();
        result.Items[0].Body.Should().Be(target, "the exact sentence's own embedding is the nearest neighbour to itself");
    }

    [SearchableEntity(Table = "vdocs_filtered")]
    public sealed class VDocFiltered : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";

        [Filterable]
        public string Region { get; init; } = "";
    }

    [SkippableFact]
    public async Task Filter_pushdown_restricts_vector_search_to_matching_region()
    {
        // Regression: filter predicates must join the vector sidecar to a base-table CTE
        // (filterable columns like Region live on vdocs_filtered, not the sidecar) rather
        // than materialising matching ids with a separate round trip.
        var provider = new FakeEmbeddingProvider(8);

        var docs = new (string Body, string Region)[]
        {
            ("The quick brown fox jumps over the lazy dog", "emea"),
            ("A stitch in time saves nine", "apac"),
            ("All that glitters is not gold", "emea"),
        };

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        var ids = await SeedFilteredAsync(conn, provider, docs);

        await using var sp = BuildServices2(provider, efSearch: 40);
        var engine = sp.GetRequiredService<IFerretEngine>();
        var dialect = sp.GetRequiredService<ISqlDialect>();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialect);

        var target = docs[2].Body; // "All that glitters is not gold" — emea, index 2
        var result = await engine.SearchOffsetAsync<VDocFiltered, Guid>(session,
            new PagedQuery<VDocFiltered, Guid>
            {
                Mode = PaginationMode.Offset,
                Search = target,
                Limit = 10,
                Filter = [new FilterClause { Field = "Region", Operator = FilterOperator.Equals, Value = "emea" }],
            });

        result.Items.Should().NotBeEmpty();
        result.Items.Should().OnlyContain(d => d.Region == "emea");
        result.Items[0].Body.Should().Be(target);

        // The apac-only document must never appear regardless of vector proximity.
        result.Items.Should().NotContain(d => d.Body == docs[1].Body);
    }

    private static ServiceProvider BuildServices2(FakeEmbeddingProvider provider, int efSearch)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(VDocFiltered).Assembly)
            .UseVectorSearch(v => { v.UseEmbeddingProvider(_ => provider); v.EfSearch = efSearch; }));
        return sc.BuildServiceProvider();
    }

    private static async Task<List<Guid>> SeedFilteredAsync(
        NpgsqlConnection conn, FakeEmbeddingProvider provider, (string Body, string Region)[] docs)
    {
        var sidecar = VectorSidecarNaming.TableName("vdocs_filtered", new VectorOptions());
        var col     = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx     = VectorSidecarNaming.IndexName(sidecar, col);

        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS vdocs_filtered CASCADE;
            CREATE TABLE vdocs_filtered (id uuid PRIMARY KEY, body text NOT NULL, region text NOT NULL);
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "vdocs_filtered", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            """);

        await conn.ExecuteAsync(
            "DELETE FROM ferret_vector_versions WHERE entity = @entity AND group_name = @group AND status = 'active'; " +
            "INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) " +
            "VALUES (@entity, @group, @model, @dims, @col, 'active')",
            new { entity = "vdocs_filtered", group = "content", model = "fake", dims = provider.Dimensions, col });

        var ids = new List<Guid>();
        foreach (var (body, region) in docs)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync(
                $"INSERT INTO vdocs_filtered (id, body, region) VALUES (@id, @body, @region); " +
                $"INSERT INTO \"{sidecar}\" (id, \"{col}\") VALUES (@id, @vec::vector);",
                new { id, body, region, vec = lit });
        }
        return ids;
    }

    [SkippableFact]
    public async Task Configured_ef_search_is_raised_to_cover_the_page_window()
    {
        // pgvector's HNSW scan returns at most ef_search candidates, so before the engine raised
        // ef_search to the page window (offset + limit + 1), a configured ef_search of 1 returned
        // ~1 row of a LIMIT 20 page. Both runs returning the full page proves the raise reaches the
        // ranking SELECT; Configured_ef_search_reaches_the_session proves the configured value does.
        var provider = new FakeEmbeddingProvider(8);

        const int n = 1000;
        var bodies = Enumerable.Range(0, n)
            .Select(i => $"document number {i} with unique content identifier alpha{i}beta")
            .ToArray();

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, bodies);

        const int limit = 20;
        var searchTerm = bodies[500];

        // WhenFiltered: under Always, Auto routing sends this 1000-row table to the exact scan,
        // which ef_search does not bound; the gate needs the unscoped HNSW path.
        await using var spLow  = BuildServices(provider, efSearch: 1, SourceScoping.WhenFiltered);
        await using var spHigh = BuildServices(provider, efSearch: 1000, SourceScoping.WhenFiltered);

        var engineLow  = spLow.GetRequiredService<IFerretEngine>();
        var engineHigh = spHigh.GetRequiredService<IFerretEngine>();

        var dialectLow  = spLow.GetRequiredService<ISqlDialect>();
        var dialectHigh = spHigh.GetRequiredService<ISqlDialect>();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };

        await using var sessionLow = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialectLow);

        await using var sessionHigh = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialectHigh);

        var resultLow = await engineLow.SearchOffsetAsync<VDoc, Guid>(sessionLow,
            new PagedQuery<VDoc, Guid> { Mode = PaginationMode.Offset, Search = searchTerm, Limit = limit });

        var resultHigh = await engineHigh.SearchOffsetAsync<VDoc, Guid>(sessionHigh,
            new PagedQuery<VDoc, Guid> { Mode = PaginationMode.Offset, Search = searchTerm, Limit = limit });

        // The engine raises ef_search to cover the page window (offset + limit + 1), so even a
        // configured ef_search of 1 can no longer starve the page: both runs return the full LIMIT.
        resultHigh.Items.Should().HaveCount(limit);
        resultHigh.Items[0].Body.Should().Be(searchTerm,
            "ef_search=1000 is exhaustive on a 1000-row dataset — exact match must rank first");
        resultLow.Items.Should().HaveCount(limit,
            "ef_search=1 is raised to offset + limit + 1, so the HNSW scan still yields the full page");
    }

    [SkippableTheory]
    [InlineData(500, 500)] // above the page window: the configured value is used as is
    [InlineData(1, 21)]    // below it: raised to offset + limit + 1
    public async Task Configured_ef_search_reaches_the_session(int configured, int expected)
    {
        var provider = new FakeEmbeddingProvider(8);
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await SeedAsync(conn, provider, ["alpha", "beta", "gamma"]);

        await using var sp = BuildServices(provider, configured, SourceScoping.WhenFiltered);
        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());

        // Npgsql traces every command it sends; the SET LOCAL batch runs on the ranking query's
        // connection and transaction.
        var sent = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                lock (sent) sent.AddRange(a.TagObjects.Select(t => t.Value).OfType<string>());
            },
        };
        ActivitySource.AddActivityListener(listener);

        await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<VDoc, Guid>(session,
            new PagedQuery<VDoc, Guid> { Mode = PaginationMode.Offset, Search = "alpha", Limit = 20 });

        lock (sent) sent.Should().Contain(s => s.Contains($"SET LOCAL hnsw.ef_search = {expected};"));
    }

    private static ServiceProvider BuildServices(
        FakeEmbeddingProvider provider, int efSearch, SourceScoping scoping = SourceScoping.Always)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(VDoc).Assembly)
            .UseSourceScoping(scoping)
            .UseVectorSearch(v => { v.UseEmbeddingProvider(_ => provider); v.EfSearch = efSearch; }));
        return sc.BuildServiceProvider();
    }

    private static async Task SeedAsync(NpgsqlConnection conn, FakeEmbeddingProvider provider, string[] bodies)
    {
        var sidecar = VectorSidecarNaming.TableName("vdocs", new VectorOptions());
        var col     = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx     = VectorSidecarNaming.IndexName(sidecar, col);

        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS vdocs CASCADE;
            CREATE TABLE vdocs (id uuid PRIMARY KEY, body text NOT NULL);
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "vdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            """);

        await conn.ExecuteAsync(
            "DELETE FROM ferret_vector_versions WHERE entity = @entity AND group_name = @group AND status = 'active'; " +
            "INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) " +
            "VALUES (@entity, @group, @model, @dims, @col, 'active')",
            new { entity = "vdocs", group = "content", model = "fake", dims = provider.Dimensions, col });

        foreach (var body in bodies)
        {
            var id  = Guid.NewGuid();
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync(
                $"INSERT INTO vdocs (id, body) VALUES (@id, @body); " +
                $"INSERT INTO \"{sidecar}\" (id, \"{col}\") VALUES (@id, @vec::vector);",
                new { id, body, vec = lit });
        }
    }
}
