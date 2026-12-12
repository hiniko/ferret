using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Embeddings;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Vector;

/// <summary>
/// Vector search never counts, and the exact scan pages deterministically. The 100 seeded rows sit
/// on only four distinct vectors, so every page boundary cuts through a run of tied distances: the
/// walks fail if a boundary drops or repeats a row. Only the exact scan orders ties by key; HNSW
/// offset paging is approximate, so its walks (VectorOffsetPagingTests) use distinct distances.
/// </summary>
[Collection("pgvector")]
public class VectorCountFreeTests
{
    private readonly PgVectorFixture _fx;
    private const int Dimensions = 8;
    private const int RowCount = 100;
    private const int FilteredRowCount = 30; // g % 10 < 3 -> "emea"
    private const string Term = "seed document for nearest neighbour search";

    public VectorCountFreeTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "vdocs_count_free")]
    public sealed class TiedDoc : ISearchableEntity<int>
    {
        public int Id { get; init; }

        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = Dimensions)]
        public string Body { get; init; } = "";

        [Filterable]
        public string Region { get; init; } = "";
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
    public async Task Vector_ignores_RequestTotalCount()
    {
        var counting = new CountingEmbeddingProvider(new FakeEmbeddingProvider(Dimensions));
        await SeedAsync(counting);
        await using var sp = BuildServices(counting, VectorFilterStrategy.Auto);
        await using var session = OpenSession(sp);

        var result = await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<TiedDoc, int>(session,
            new PagedQuery<TiedDoc, int>
            {
                Mode = PaginationMode.Offset, Search = Term, Limit = 10, Page = 1, RequestTotalCount = true,
            });

        result.TotalCount.Should().BeNull();
        result.HasMore.Should().BeTrue();
        result.Items.Should().HaveCount(10);
    }

    [SkippableFact]
    public async Task Vector_past_end_embeds_once()
    {
        var counting = new CountingEmbeddingProvider(new FakeEmbeddingProvider(Dimensions));
        await SeedAsync(counting);
        await using var sp = BuildServices(counting, VectorFilterStrategy.Auto);
        await using var session = OpenSession(sp);

        var result = await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<TiedDoc, int>(session,
            new PagedQuery<TiedDoc, int>
            {
                Mode = PaginationMode.Offset, Search = Term, Limit = 10, Page = 99,
            });

        result.Items.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
        result.TotalCount.Should().BeNull();
        counting.Calls.Should().Be(1);
    }

    [SkippableFact]
    public async Task Vector_deep_page_beyond_ef_search_cap_does_not_throw()
    {
        var provider = new FakeEmbeddingProvider(Dimensions);
        await SeedAsync(provider);
        // AlwaysIndex: the scoped search must take the index path, the one that sets ef_search.
        await using var sp = BuildServices(provider, VectorFilterStrategy.AlwaysIndex, efSearch: 40);
        await using var session = OpenSession(sp);
        using var capture = new NpgsqlCommandCapture();

        // offset 1225 + limit 25 + 1 > 1000: unclamped, SET LOCAL hnsw.ef_search would be rejected.
        var act = async () => await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<TiedDoc, int>(session,
            new PagedQuery<TiedDoc, int>
            {
                Mode = PaginationMode.Offset, Search = Term, Limit = 25, Page = 50,
            });

        await act.Should().NotThrowAsync();
        capture.Texts.Should().Contain(s => s.Contains("SET LOCAL hnsw.ef_search = 1000;"));
    }

    [SkippableTheory]
    [InlineData(false, 7)]
    [InlineData(false, 10)]
    [InlineData(true, 7)]
    [InlineData(true, 10)]
    public async Task Exact_scan_walks_tied_distances_every_page_once_to_the_exact_last_page(bool filtered, int limit)
    {
        var provider = new FakeEmbeddingProvider(Dimensions);
        await SeedAsync(provider);
        // The default SourceScoping.Always scopes even the unfiltered search, so both route.
        await using var sp = BuildServices(provider, VectorFilterStrategy.AlwaysExact);
        await using var session = OpenSession(sp);
        var engine = sp.GetRequiredService<IFerretEngine>();
        var expected = filtered ? FilteredRowCount : RowCount;

        var seen = new List<int>();
        for (var page = 1; ; page++)
        {
            var result = await engine.SearchOffsetAsync<TiedDoc, int>(session,
                new PagedQuery<TiedDoc, int>
                {
                    Mode = PaginationMode.Offset, Search = Term, Limit = limit, Page = page,
                    Filter = filtered
                        ? [new FilterClause { Field = "Region", Operator = FilterOperator.Equals, Value = "emea" }]
                        : [],
                });
            seen.AddRange(result.Items.Select(d => d.Id));
            if (!result.HasMore) break;
            page.Should().BeLessThan(expected, "HasMore must go false");
        }

        seen.Should().HaveCount(expected);
        seen.Should().OnlyHaveUniqueItems();
        if (filtered) seen.Should().OnlyContain(id => id % 10 < 3);
    }

    private IFerretSession OpenSession(ServiceProvider sp)
    {
        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        return new DapperSession(ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
    }

    private static ServiceProvider BuildServices(IEmbeddingProvider provider, VectorFilterStrategy strategy, int efSearch = RowCount)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(TiedDoc).Assembly)
            .UseVectorSearch(v =>
            {
                v.UseEmbeddingProvider(_ => provider);
                v.EfSearch = efSearch;
                v.FilterStrategy = strategy;
            }));
        return sc.BuildServiceProvider();
    }

    private async Task SeedAsync(IEmbeddingProvider provider)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        var sidecar = VectorSidecarNaming.TableName("vdocs_count_free", new VectorOptions());
        var col = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx = VectorSidecarNaming.IndexName(sidecar, col);

        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS vdocs_count_free CASCADE;
            CREATE TABLE vdocs_count_free (id int PRIMARY KEY, body text NOT NULL, region text NOT NULL);
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "vdocs_count_free", null, "id", "int")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, provider.Dimensions)}
            """);
        await conn.ExecuteAsync(
            "DELETE FROM ferret_vector_versions WHERE entity = @entity AND group_name = @group AND status = 'active'; " +
            "INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) " +
            "VALUES (@entity, @group, @model, @dims, @col, 'active')",
            new { entity = "vdocs_count_free", group = "content", model = provider.ModelId, dims = provider.Dimensions, col });

        // Four distinct vectors, 25 rows each: every page boundary lands inside a tie.
        await conn.ExecuteAsync($"""
            INSERT INTO vdocs_count_free (id, body, region)
            SELECT g, 'document number ' || g, CASE WHEN g % 10 < 3 THEN 'emea' ELSE 'apac' END
            FROM generate_series(1, {RowCount}) g;

            INSERT INTO "{sidecar}" (id, "{col}")
            SELECT g, (SELECT array_agg(CASE WHEN d = g % 4 + 1 THEN 1.0 ELSE 0.2 END ORDER BY d)::vector({Dimensions})
                       FROM generate_series(1, {Dimensions}) d)
            FROM generate_series(1, {RowCount}) g;

            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            ANALYZE vdocs_count_free;
            ANALYZE "{sidecar}";
            """);
    }
}
