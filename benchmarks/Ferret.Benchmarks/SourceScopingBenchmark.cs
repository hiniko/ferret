using System.Data.Common;
using BenchmarkDotNet.Attributes;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Benchmarks.Infrastructure;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Configuration;
using Ferret.Core.DependencyInjection;
using Ferret.Core.Embeddings;
using Ferret.Core.Engine;
using Ferret.Core.Sql;
using Ferret.Hydration.Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ferret.Benchmarks;

/// <summary>Which scoping/routing combination is measured. Always* variants carry the vector routing cost.</summary>
public enum ScopingVariant
{
    /// <summary>SourceScoping.WhenFiltered: unfiltered search reads the sidecar alone; vector uses HNSW directly.</summary>
    WhenFiltered,

    /// <summary>SourceScoping.Always + VectorFilterStrategy.Auto (the default): adds the EXPLAIN-estimate round trip;
    /// tables estimated at or below ExactScanThreshold (10k) exact-scan instead of using HNSW.</summary>
    AlwaysAuto,

    /// <summary>SourceScoping.Always + VectorFilterStrategy.AlwaysIndex: scoping cost without the estimate round trip.</summary>
    AlwaysIndex,
}

/// <summary>
/// Source tables are narrow (id + one text column), which likely understates the cost of joining them
/// under Always; wide real-world tables will be worse.
/// Cost of SourceScoping.Always (default) versus WhenFiltered for unfiltered, RLS-free full-text and
/// vector search. Full-text routing is identical across the Always variants, so the
/// AlwaysIndex FullTextOffset case is filtered out in BenchmarkConfig.
/// RowCount 10_000 sits at ExactScanThreshold, so AlwaysAuto takes the exact-scan path there and the
/// HNSW path at 100_000.
/// </summary>
[MemoryDiagnoser]
public class SourceScopingBenchmark
{
    private const int Dimensions = 8;
    private const string Term = "needle"; // in 1% of full-text rows
    private const string VectorTerm = "seed document for nearest neighbour search";

    private BenchPostgresHarness _harness = null!;
    private IFerretEngine _engine = null!;

    [Params(10_000, 100_000)]
    public int RowCount { get; set; }

    [Params(ScopingVariant.WhenFiltered, ScopingVariant.AlwaysAuto, ScopingVariant.AlwaysIndex)]
    public ScopingVariant Variant { get; set; }

    [SearchableEntity(Table = "bench_scope_ft")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class ScopeFtDoc : ISearchableEntity<int>
    {
        public int Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "bench_scope_vec")]
    public sealed class ScopeVecDoc : ISearchableEntity<int>
    {
        public int Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = Dimensions)]
        public string Body { get; init; } = "";
    }

    [GlobalSetup]
    public async Task GlobalSetup()
    {
        _harness = new BenchPostgresHarness("pgvector/pgvector:pg17");
        await _harness.StartAsync();
        await SeedAsync();

        var scoping = Variant == ScopingVariant.WhenFiltered ? SourceScoping.WhenFiltered : SourceScoping.Always;
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o
            .ScanAssembly(typeof(SourceScopingBenchmark).Assembly)
            .UseSourceScoping(scoping)
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v =>
            {
                v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(Dimensions));
                v.FilterStrategy = Variant == ScopingVariant.AlwaysIndex
                    ? VectorFilterStrategy.AlwaysIndex
                    : VectorFilterStrategy.Auto;
            }));
        _engine = sc.BuildServiceProvider().GetRequiredService<IFerretEngine>();

        // Warm both paths so first-use cost (plan/estimate caches, metadata) is outside the measurement.
        await FullTextOffset();
        await VectorOffset();
    }

    [GlobalCleanup]
    public async Task GlobalCleanup() => await _harness.DisposeAsync();

    [Benchmark]
    public async Task<int> FullTextOffset() => await SearchAsync<ScopeFtDoc>(Term);

    [Benchmark]
    public async Task<int> VectorOffset() => await SearchAsync<ScopeVecDoc>(VectorTerm);

    private async Task<int> SearchAsync<T>(string term) where T : class, ISearchableEntity<int>
    {
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_harness.ConnectionString)),
            new PostgresDialect());
        var result = await _engine.SearchOffsetAsync<T, int>(session, new PagedQuery<T, int>
        {
            Mode = PaginationMode.Offset,
            Search = term,
            Limit = 25,
            Page = 1,
        });
        return result.Items.Count;
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var vo = new VectorOptions();
        var ftSide = FullTextSidecarNaming.TableName("bench_scope_ft", ft);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);
        var vSide = VectorSidecarNaming.TableName("bench_scope_vec", vo);
        var vCol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);
        var provider = new FakeEmbeddingProvider(Dimensions);

        await using var conn = new NpgsqlConnection(_harness.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            {VectorDdlBuilder.EnsureExtension()}
            CREATE TABLE bench_scope_ft (id int PRIMARY KEY, body text NOT NULL);
            CREATE TABLE bench_scope_vec (id int PRIMARY KEY, body text NOT NULL);
            {FullTextDdlBuilder.CreateSidecarTable(ftSide, null, "bench_scope_ft", null, "id", "int")}
            {FullTextDdlBuilder.AddGroupColumn(ftSide, null, ftCol)}
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(vSide, null, "bench_scope_vec", null, "id", "int")}
            {VectorDdlBuilder.AddGroupColumn(vSide, null, vCol, Dimensions)}
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status)
            VALUES ('public.bench_scope_vec', 'content', '{provider.ModelId}', {Dimensions}, '{vCol}', 'active');
            """);

        // Server-side seed (no embedding round trips): ~1% of full-text rows contain the term; vectors are random,
        // one row is overwritten to exactly match the query embedding so the nearest neighbour is defined.
        // Fixed seed so every run (and every variant's container) gets the same vectors.
        await conn.ExecuteAsync("SELECT setseed(0.42)");
        await conn.ExecuteAsync($"""
            INSERT INTO bench_scope_ft (id, body)
            SELECT g, CASE WHEN g % 100 = 0 THEN 'quarterly {Term} report ' || g ELSE 'ordinary filler text ' || g END
            FROM generate_series(1, {RowCount}) g;
            INSERT INTO "{ftSide}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM bench_scope_ft;
            {FullTextDdlBuilder.CreateGroupIndex(ftSide, null, FullTextSidecarNaming.IndexName(ftSide, ftCol), ftCol)}

            INSERT INTO bench_scope_vec (id, body) SELECT g, 'document number ' || g FROM generate_series(1, {RowCount}) g;
            INSERT INTO "{vSide}" (id, "{vCol}")
            SELECT g, (SELECT array_agg(random())::vector({Dimensions}) FROM generate_series(1, {Dimensions}) WHERE g > 0)
            FROM generate_series(1, {RowCount}) g;
            """, commandTimeout: 300);

        var vec = await provider.EmbedAsync(VectorTerm, default);
        var lit = "[" + string.Join(",", vec.Select(f => f.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]";
        await conn.ExecuteAsync($"""
            UPDATE "{vSide}" SET "{vCol}" = @vec::vector WHERE id = 1;
            {VectorDdlBuilder.CreateGroupIndex(vSide, null, VectorSidecarNaming.IndexName(vSide, vCol), vCol, m: 16, efConstruction: 64)}
            """, new { vec = lit }, commandTimeout: 300);

        // VACUUM (ANALYZE) after the bulk load: sets visibility maps (index-only scans) and fresh stats.
        // Separate statements; VACUUM cannot run inside a transaction block or a multi-statement command.
        foreach (var table in new[] { "bench_scope_ft", ftSide, "bench_scope_vec", vSide })
            await conn.ExecuteAsync($"VACUUM (ANALYZE) \"{table}\"", commandTimeout: 300);
    }
}
