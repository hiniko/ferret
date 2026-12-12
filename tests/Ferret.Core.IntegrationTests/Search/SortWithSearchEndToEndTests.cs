using System.Data.Common;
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

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// Issue #31: an explicit sort wins over rank when a search term is set. Trigram and full-text
/// sort every match; vector and hybrid sort a fixed relevance window
/// (<c>WithSortedSearchCandidateLimit</c>).
/// </summary>
[Collection("pgvector")]
public class SortWithSearchEndToEndTests
{
    private readonly PgVectorFixture _fx;
    private static readonly FakeEmbeddingProvider Provider = new(8);
    private const int Window = 6;

    public SortWithSearchEndToEndTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "sdocs")]
    public sealed class SDocTrgm : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable, Sortable] public string Name { get; init; } = "";
    }

    [SearchableEntity(Table = "sdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class SDocFt : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
        public string Category { get; init; } = "";
    }

    [SearchableEntity(Table = "sdocs")]
    [SearchGroup("content")]
    public sealed class SDocVec : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
    }

    [SearchableEntity(Table = "sdocs")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class SDocHybrid : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
        [Sortable] public string Name { get; init; } = "";
    }

    private static readonly SortClause NameAsc = new() { Field = "Name", Direction = SortDirection.Ascending };
    private static readonly SortClause NameDesc = new() { Field = "Name", Direction = SortDirection.Descending };

    // Ten matches whose rank order is the REVERSE of their name order (the "widget j" title
    // repeats the term most), so a sorted page can never pass by matching rank order; two misses.
    private static readonly string[] MatchNames = ["widget a", "widget b", "widget c", "widget d", "widget e",
                                                   "widget f", "widget g", "widget h", "widget i", "widget j"];

    [SkippableFact]
    public async Task Trigram_sort_orders_every_match_across_pages()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        var names = await WalkOffsetAsync<SDocTrgm>(sp, "widget", [NameAsc], limit: 4, pages: 3, d => d.Name, expectedRows: 10, counted: true);

        names.Should().Equal(MatchNames);
    }

    [SkippableFact]
    public async Task FullText_sort_orders_every_match_across_pages()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        var names = await WalkOffsetAsync<SDocFt>(sp, "reindexing", [NameAsc], limit: 4, pages: 3, d => d.Name, expectedRows: 10, counted: true);

        names.Should().Equal(MatchNames);
    }

    [SkippableFact]
    public async Task FullText_sort_is_honoured_by_the_search_cursor()
    {
        await SeedAsync();
        await using var sp = BuildServices();
        var engine = sp.GetRequiredService<IFerretEngine>();
        await using var session = Session(sp);

        var names = new List<string>();
        string? cursor = null;
        for (var i = 0; i < 3; i++)
        {
            var page = await engine.SearchCursorAsync<SDocFt, Guid>(session, new PagedQuery<SDocFt, Guid>
            {
                Mode = PaginationMode.Cursor, Search = "reindexing", Sort = [NameAsc], Limit = 4,
                Cursor = cursor, CursorDirection = cursor is null ? CursorDirection.None : CursorDirection.Forward,
            });
            names.AddRange(page.Items.Select(d => d.Name));
            cursor = page.NextCursor;
        }

        names.Should().Equal(MatchNames);
    }

    [SkippableFact]
    public async Task FullText_without_sort_keeps_rank_order()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        var result = await SearchAsync<SDocFt>(sp, "reindexing", [], limit: 3);

        result.Items.Select(d => d.Name).Should().Equal("widget j", "widget i", "widget h");
    }

    [SkippableFact]
    public async Task Sort_on_a_non_sortable_field_with_search_is_a_query_error()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        var act = () => SearchAsync<SDocFt>(sp, "reindexing",
            [new SortClause { Field = "Category", Direction = SortDirection.Ascending }], limit: 3);

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("Category");
    }

    [SkippableFact]
    public async Task Vector_sort_orders_the_relevance_window_across_pages()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        // The window is the Window nearest rows, exactly as unsorted search ranks them.
        var nearest = await SearchAsync<SDocVec>(sp, "reindexing", [], limit: Window);
        nearest.HasMore.Should().BeTrue(); // more rows than the window

        var names = await WalkOffsetAsync<SDocVec>(sp, "reindexing", [NameAsc], limit: 2, pages: 3, d => d.Name, expectedRows: Window, counted: false);

        names.Should().Equal(nearest.Items.Select(d => d.Name).Order(StringComparer.Ordinal));
        (await SearchAsync<SDocVec>(sp, "reindexing", [NameAsc], limit: 2, page: 4)).Items.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Hybrid_sort_orders_the_relevance_window_across_pages()
    {
        await SeedAsync();
        await using var sp = BuildServices();

        var top = await SearchAsync<SDocHybrid>(sp, "reindexing", [], limit: Window);
        top.HasMore.Should().BeTrue(); // more rows than the window

        var names = await WalkOffsetAsync<SDocHybrid>(sp, "reindexing", [NameDesc], limit: 2, pages: 3, d => d.Name, expectedRows: Window, counted: false);

        names.Should().Equal(top.Items.Select(d => d.Name).OrderDescending(StringComparer.Ordinal));
        (await SearchAsync<SDocHybrid>(sp, "reindexing", [NameDesc], limit: 2, page: 4)).Items.Should().BeEmpty();
    }

    // A sorted page reads the same Window nearest rows whatever the page, so hnsw.ef_search is
    // sized by the window: sized by the page it grows page by page and, with iterative scan off,
    // moves the window. Window 6, ef 1: page 3 of 2 is 6 (window), never 7 (offset 4 + fetch 3).
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sorted_deep_page_sizes_ef_search_by_the_window_not_the_page(bool hybrid)
    {
        await SeedAsync();
        await using var sp = BuildServices(efSearch: 1);
        using var capture = new NpgsqlCommandCapture();

        if (hybrid) await SearchAsync<SDocHybrid>(sp, "reindexing", [NameDesc], limit: 2, page: 3);
        else await SearchAsync<SDocVec>(sp, "reindexing", [NameAsc], limit: 2, page: 3);

        capture.Texts.Should().Contain(t => t.Contains($"SET LOCAL hnsw.ef_search = {Window};"))
            .And.NotContain(t => t.Contains("SET LOCAL hnsw.ef_search = 7;"));
    }

    private async Task<List<string>> WalkOffsetAsync<T>(
        ServiceProvider sp, string term, IReadOnlyList<SortClause> sort, int limit, int pages,
        Func<T, string> name, int expectedRows, bool counted)
        where T : class
    {
        var names = new List<string>();
        for (var p = 1; p <= pages; p++)
        {
            var page = await SearchAsync<T>(sp, term, sort, limit, p);
            // Vector and hybrid never count; trigram and full-text count every match on request.
            page.TotalCount.Should().Be(counted ? expectedRows : null);
            names.AddRange(page.Items.Select(name));
        }
        names.Should().OnlyHaveUniqueItems().And.HaveCount(Math.Min(expectedRows, limit * pages));
        return names;
    }

    private async Task<OffsetResult<T>> SearchAsync<T>(
        ServiceProvider sp, string term, IReadOnlyList<SortClause> sort, int limit, int page = 1)
        where T : class
    {
        var engine = sp.GetRequiredService<IFerretEngine>();
        await using var session = Session(sp);
        return await engine.SearchOffsetAsync<T, Guid>(session,
            new PagedQuery<T, Guid> { Mode = PaginationMode.Offset, Search = term, Sort = sort, Limit = limit, Page = page, RequestTotalCount = true });
    }

    private DapperSession Session(ServiceProvider sp) => new(
        _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
        sp.GetRequiredService<ISqlDialect>());

    private static ServiceProvider BuildServices(int? efSearch = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(SDocFt).Assembly)
            .WithSortedSearchCandidateLimit(Window)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "english")
            .UseVectorSearch(v =>
            {
                v.UseEmbeddingProvider(_ => Provider);
                if (efSearch is { } ef)
                {
                    v.EfSearch = ef;
                    // The index path is the one that sets ef_search; Auto would exact-scan this tiny table.
                    v.FilterStrategy = VectorFilterStrategy.AlwaysIndex;
                }
            })
            .UseHybridSearch(_ => { }));
        return sc.BuildServiceProvider();
    }

    private async Task SeedAsync()
    {
        var sidecar = VectorSidecarNaming.TableName("sdocs", new VectorOptions());
        var col = VectorSidecarNaming.ColumnName("content", new VectorOptions(), VectorSidecarNaming.CurrentVersion);
        var idx = VectorSidecarNaming.IndexName(sidecar, col);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            DROP TABLE IF EXISTS "{sidecar}" CASCADE;
            DROP TABLE IF EXISTS sdocs_search CASCADE;
            DROP TABLE IF EXISTS sdocs CASCADE;
            CREATE TABLE sdocs (id uuid PRIMARY KEY, name text NOT NULL, title text NOT NULL, body text NOT NULL,
                                category text NOT NULL DEFAULT 'x');
            CREATE TABLE sdocs_search (
                id uuid PRIMARY KEY REFERENCES sdocs(id) ON DELETE CASCADE,
                content_tsv tsvector,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE OR REPLACE FUNCTION sdocs_search_sync() RETURNS trigger AS $$
            BEGIN
                INSERT INTO sdocs_search (id, content_tsv) VALUES (NEW.id, to_tsvector('english', NEW.title))
                ON CONFLICT (id) DO UPDATE SET content_tsv = EXCLUDED.content_tsv;
                RETURN NEW;
            END $$ LANGUAGE plpgsql;
            CREATE TRIGGER sdocs_search_sync_t AFTER INSERT ON sdocs FOR EACH ROW EXECUTE FUNCTION sdocs_search_sync();

            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(sidecar, null, "sdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(sidecar, null, col, Provider.Dimensions)}
            {VectorDdlBuilder.CreateGroupIndex(sidecar, null, idx, col, m: 16, efConstruction: 64)}
            DELETE FROM ferret_vector_versions WHERE entity = 'sdocs';
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status)
            VALUES ('sdocs', 'content', 'fake', {Provider.Dimensions}, '{col}', 'active');
            """);

        var rows = MatchNames
            .Select((n, i) => (Name: n, Title: string.Join(' ', Enumerable.Repeat("reindexing", i + 1)) + " notes", Body: $"body {n}"))
            .Append((Name: "zzz other", Title: "unrelated heading", Body: "body other"))
            .Append((Name: "qqq misc", Title: "nothing here", Body: "body misc"))
            .Reverse(); // insertion order must not decide the result order
        foreach (var (name, title, body) in rows)
        {
            var id = Guid.NewGuid();
            await conn.ExecuteAsync("INSERT INTO sdocs (id, name, title, body) VALUES (@id, @name, @title, @body)",
                new { id, name, title, body });
            var vec = await Provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            await conn.ExecuteAsync($"INSERT INTO \"{sidecar}\" (id, \"{col}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }
    }
}
