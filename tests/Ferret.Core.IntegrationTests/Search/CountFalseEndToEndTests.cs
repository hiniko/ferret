using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Configuration;
using Ferret.Core.Diagnostics;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// Issue #30: <c>RequestTotalCount = false</c> skips the count. Every page must match the
/// counted page (items, <c>HasMore</c>, <c>HasPrev</c>) with <c>TotalCount</c> null, on every
/// offset path, at exact-boundary and non-boundary page sizes and past the end.
/// </summary>
[Collection("pgvector")]
public class CountFalseEndToEndTests
{
    private readonly PgVectorFixture _fx;
    private static readonly FakeEmbeddingProvider Provider = new(8);
    private const int Window = 6;

    public CountFalseEndToEndTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cdocs")]
    public sealed class CDocTrgm : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable, Sortable] public string Name { get; init; } = "";
        [Filterable] public string Category { get; init; } = "";
    }

    [SearchableEntity(Table = "cdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class CDocFt : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
    }

    [SearchableEntity(Table = "cdocs")]
    [SearchGroup("content")]
    public sealed class CDocVec : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
        [Filterable] public string Category { get; init; } = "";
    }

    [SearchableEntity(Table = "cdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class CDocHybrid : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
    }

    private static readonly SortClause NameAsc = new() { Field = "Name", Direction = SortDirection.Ascending };
    private static readonly FilterClause CategoryA = new() { Field = "Category", Operator = FilterOperator.Equals, Value = "a" };

    [SkippableFact]
    public async Task Browse_without_count_derives_HasMore_from_the_extra_row()
    {
        await SeedAsync();
        await using var sp = BuildServices(SourceScoping.Always);

        // 12 rows. Limit 4: page 3 ends exactly on the last row.
        (await RunAsync<CDocTrgm>(sp, null, [], [], limit: 4, page: 2, count: false)).HasMore.Should().BeTrue();
        var boundary = await RunAsync<CDocTrgm>(sp, null, [], [], limit: 4, page: 3, count: false);
        boundary.Items.Should().HaveCount(4);
        boundary.HasMore.Should().BeFalse();
        boundary.TotalCount.Should().BeNull();
        // Limit 5: page 3 is a short last page.
        (await RunAsync<CDocTrgm>(sp, null, [], [], limit: 5, page: 2, count: false)).HasMore.Should().BeTrue();
        var shortPage = await RunAsync<CDocTrgm>(sp, null, [], [], limit: 5, page: 3, count: false);
        shortPage.Items.Should().HaveCount(2);
        shortPage.HasMore.Should().BeFalse();

        var past = await RunAsync<CDocTrgm>(sp, null, [], [], limit: 5, page: 9, count: false);
        past.Items.Should().BeEmpty();
        past.TotalCount.Should().BeNull();
        past.HasPrev.Should().BeTrue();

        (await RunAsync<CDocTrgm>(sp, null, [], [], limit: 5, page: 9, count: true)).TotalCount.Should().Be(12);

        await AssertMatchesCountedAsync<CDocTrgm>(sp, null, [NameAsc], []);
        await AssertMatchesCountedAsync<CDocTrgm>(sp, null, [], [CategoryA]);
    }

    [SkippableTheory]
    [InlineData(SourceScoping.Always)]
    [InlineData(SourceScoping.WhenFiltered)]
    public async Task Search_without_count_matches_the_counted_pages(SourceScoping scoping)
    {
        await SeedAsync();
        await using var sp = BuildServices(scoping);

        await AssertMatchesCountedAsync<CDocTrgm>(sp, "widget", [], []);
        await AssertMatchesCountedAsync<CDocTrgm>(sp, "widget", [NameAsc], [CategoryA]);
        await AssertMatchesCountedAsync<CDocFt>(sp, "reindexing", [], []);
        await AssertMatchesCountedAsync<CDocFt>(sp, "reindexing", [NameAsc], []);
        await AssertMatchesCountedAsync<CDocVec>(sp, "reindexing", [], []);
        await AssertMatchesCountedAsync<CDocVec>(sp, "reindexing", [], [CategoryA]); // vector filter routing
        await AssertMatchesCountedAsync<CDocVec>(sp, "reindexing", [NameAsc], []);    // sorted window
        await AssertMatchesCountedAsync<CDocHybrid>(sp, "reindexing", [], []);
        await AssertMatchesCountedAsync<CDocHybrid>(sp, "reindexing", [NameAsc], []); // sorted window
    }

    // Walks every page (and one past the end) at page sizes that do and do not divide the total.
    private async Task AssertMatchesCountedAsync<T>(
        ServiceProvider sp, string? term, IReadOnlyList<SortClause> sort, IReadOnlyList<FilterClause> filter)
        where T : class, ISearchableEntity<Guid>
    {
        var total = (await RunAsync<T>(sp, term, sort, filter, limit: 100, page: 1, count: true)).TotalCount!.Value;
        total.Should().BeGreaterThan(1);
        foreach (var limit in new[] { 2, 3, 4, 5 })
        {
            for (var page = 1; page <= total / limit + 2; page++)
            {
                var counted = await RunAsync<T>(sp, term, sort, filter, limit, page, count: true);
                var uncounted = await RunAsync<T>(sp, term, sort, filter, limit, page, count: false);
                var because = $"{typeof(T).Name} q={term} sort={sort.Count} filter={filter.Count} limit={limit} page={page}";

                uncounted.TotalCount.Should().BeNull(because);
                uncounted.Items.Select(i => i.Id).Should().Equal(counted.Items.Select(i => i.Id), because);
                uncounted.HasMore.Should().Be(counted.HasMore, because);
                uncounted.HasPrev.Should().Be(counted.HasPrev, because);
            }
        }
    }

    private async Task<OffsetResult<T>> RunAsync<T>(
        ServiceProvider sp, string? term, IReadOnlyList<SortClause> sort, IReadOnlyList<FilterClause> filter,
        int limit, int page, bool count)
        where T : class
    {
        var engine = sp.GetRequiredService<IFerretEngine>();
        await using var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        var statements = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == FerretDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.GetTagItem("db.statement") is string sql && sql.Contains("cdocs")) statements.Enqueue(sql);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var result = await engine.SearchOffsetAsync<T, Guid>(session, new PagedQuery<T, Guid>
        {
            Mode = PaginationMode.Offset, Search = term, Sort = sort, Filter = filter,
            Limit = limit, Page = page, RequestTotalCount = count,
        });

        statements.Should().NotBeEmpty();
        if (!count) statements.Should().NotContain(sql => sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static ServiceProvider BuildServices(SourceScoping scoping)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(CDocFt).Assembly)
            .WithSortedSearchCandidateLimit(Window)
            .WithStatementLogging()
            .UseSourceScoping(scoping)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "english")
            .UseVectorSearch(v => v.UseEmbeddingProvider(_ => Provider))
            .UseHybridSearch(_ => { }));
        return sc.BuildServiceProvider();
    }

    private async Task SeedAsync()
    {
        var sidecar = VectorSidecarNaming.TableName("cdocs", new VectorOptions());
        var col = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx = VectorSidecarNaming.IndexName(sidecar, col);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS cdocs_search CASCADE;
            DROP TABLE IF EXISTS cdocs CASCADE;
            CREATE TABLE cdocs (id uuid PRIMARY KEY, name text NOT NULL, title text NOT NULL, body text NOT NULL,
                                category text NOT NULL);
            CREATE TABLE cdocs_search (
                id uuid PRIMARY KEY REFERENCES cdocs(id) ON DELETE CASCADE,
                content_tsv tsvector,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE OR REPLACE FUNCTION cdocs_search_sync() RETURNS trigger AS $$
            BEGIN
                INSERT INTO cdocs_search (id, content_tsv) VALUES (NEW.id, to_tsvector('english', NEW.title))
                ON CONFLICT (id) DO UPDATE SET content_tsv = EXCLUDED.content_tsv;
                RETURN NEW;
            END $$ LANGUAGE plpgsql;
            CREATE TRIGGER cdocs_search_sync_t AFTER INSERT ON cdocs FOR EACH ROW EXECUTE FUNCTION cdocs_search_sync();

            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "cdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, Provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            DELETE FROM ferret_vector_versions WHERE entity = 'cdocs';
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status)
            VALUES ('cdocs', 'content', 'fake', {Provider.Dimensions}, '{col}', 'active');
            """);

        // Ten matches for "widget" / "reindexing", two misses; categories alternate a/b.
        var rows = Enumerable.Range(0, 10)
            .Select(i => (Name: $"widget {(char)('a' + i)}",
                          Title: string.Join(' ', Enumerable.Repeat("reindexing", i + 1)) + " notes"))
            .Append((Name: "zzz other", Title: "unrelated heading"))
            .Append((Name: "qqq misc", Title: "nothing here"))
            .Select((r, i) => (r.Name, r.Title, Body: $"body {r.Name}", Category: i % 2 == 0 ? "a" : "b"));
        foreach (var (name, title, body, category) in rows)
        {
            var id = Guid.NewGuid();
            await conn.ExecuteAsync("INSERT INTO cdocs (id, name, title, body, category) VALUES (@id, @name, @title, @body, @category)",
                new { id, name, title, body, category });
            var vec = await Provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync($"INSERT INTO \"{sidecar}\" (id, \"{col}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }
    }
}
