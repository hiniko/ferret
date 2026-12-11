using System.Data.Common;
using Ferret.Abstractions;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Core.IntegrationTests.Vector;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Hybrid;

/// <summary>
/// Exact-last-page and past-end paging on a trigram + vector hybrid, and exact-last-page search
/// cursors on vector and hybrid. 4 rows, <c>Limit = 2</c>: page 2 is exactly full.
/// </summary>
[Collection("pgvector")]
public class TrigramVectorPagingTests
{
    private readonly PgVectorFixture _fx;

    public TrigramVectorPagingTests(PgVectorFixture fx) => _fx = fx;

    // Hybrid: trigram (Title) + vector (Body).
    [SearchableEntity(Table = "tvp_hdocs")]
    public sealed class TvpHybridDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "tvp_vdocs")]
    public sealed class TvpVectorDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
    }

    [SkippableFact]
    public async Task Trigram_vector_hybrid_exact_last_page_has_no_more()
    {
        await SeedAsync("tvp_hdocs", hybrid: true);
        await using var sp = VectorBaseFilterTests.Services<TvpHybridDoc>();

        var page1 = await OffsetAsync<TvpHybridDoc>(sp, page: 1);
        var page2 = await OffsetAsync<TvpHybridDoc>(sp, page: 2);

        page1.HasMore.Should().BeTrue();
        page2.Items.Should().HaveCount(2);
        page2.HasMore.Should().BeFalse();
        page2.TotalCount.Should().BeNull("hybrid never counts");
        page1.Items.Concat(page2.Items).Select(d => d.Id).Should().OnlyHaveUniqueItems();
    }

    [SkippableFact]
    public async Task Trigram_vector_hybrid_past_end_is_empty()
    {
        await SeedAsync("tvp_hdocs", hybrid: true);
        await using var sp = VectorBaseFilterTests.Services<TvpHybridDoc>();

        var r = await OffsetAsync<TvpHybridDoc>(sp, page: 9);

        r.Items.Should().BeEmpty();
        r.HasMore.Should().BeFalse();
        r.TotalCount.Should().BeNull();
    }

    [SkippableFact]
    public async Task Hybrid_search_cursor_exact_last_page_has_no_next_cursor()
    {
        await SeedAsync("tvp_hdocs", hybrid: true);
        await using var sp = VectorBaseFilterTests.Services<TvpHybridDoc>();

        var (page1, page2) = await CursorPagesAsync<TvpHybridDoc>(sp);

        page1.HasMore.Should().BeTrue();
        page2.Items.Should().HaveCount(2);
        page2.HasMore.Should().BeFalse();
        page2.NextCursor.Should().BeNull();
        page1.Items.Select(d => d.Id).Should().NotIntersectWith(page2.Items.Select(d => d.Id));
    }

    [SkippableFact]
    public async Task Vector_search_cursor_exact_last_page_has_no_next_cursor()
    {
        await SeedAsync("tvp_vdocs", hybrid: false);
        await using var sp = VectorBaseFilterTests.Services<TvpVectorDoc>();

        var (page1, page2) = await CursorPagesAsync<TvpVectorDoc>(sp);

        page1.HasMore.Should().BeTrue();
        page2.Items.Should().HaveCount(2);
        page2.HasMore.Should().BeFalse();
        page2.NextCursor.Should().BeNull();
        page1.Items.Select(d => d.Id).Should().NotIntersectWith(page2.Items.Select(d => d.Id));
    }

    private Task SeedAsync(string table, bool hybrid) =>
        VectorBaseFilterTests.SeedRowsAsync(_fx.ConnectionString, table, hybrid,
            Enumerable.Range(1, 4).Select(i => (Guid.NewGuid(), $"alpha report {i}", false)).ToList());

    private DapperSession Open(ServiceProvider sp) => new(
        _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
        sp.GetRequiredService<ISqlDialect>());

    private async Task<OffsetResult<T>> OffsetAsync<T>(ServiceProvider sp, int page) where T : class
    {
        await using var session = Open(sp);
        return await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<T, Guid>(session,
            new PagedQuery<T, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 2, Page = page });
    }

    private async Task<(CursorResult<T> First, CursorResult<T> Second)> CursorPagesAsync<T>(ServiceProvider sp) where T : class
    {
        await using var session = Open(sp);
        var engine = sp.GetRequiredService<IFerretEngine>();
        var first = await engine.SearchCursorAsync<T, Guid>(session,
            new PagedQuery<T, Guid> { Mode = PaginationMode.Cursor, Search = "report", Limit = 2 });
        var second = await engine.SearchCursorAsync<T, Guid>(session,
            new PagedQuery<T, Guid>
            {
                Mode = PaginationMode.Cursor, Search = "report", Limit = 2,
                Cursor = first.NextCursor, CursorDirection = CursorDirection.Forward,
            });
        return (first, second);
    }
}
