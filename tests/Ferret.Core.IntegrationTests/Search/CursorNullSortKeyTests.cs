using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Models;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

[Collection("postgres")]
public class CursorNullSortKeyTests : IAsyncLifetime
{
    private ServiceProvider? _sp;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_sp is not null) await _sp.DisposeAsync();
    }

    private readonly PostgresFixture _fx;

    public CursorNullSortKeyTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_null_sort_docs")]
    public sealed class NullSortDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public string? Title { get; init; }
        [Sortable] public DateTimeOffset? PublishedAt { get; init; }
        [Sortable] public string Category { get; init; } = "";
    }

    // Declared non-null (NRT) over a column that holds NULLs: the annotation mismatch.
    [SearchableEntity(Table = "cursor_null_sort_docs")]
    public sealed class NonNullDeclaredDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public string Title { get; init; } = null!; // null! so Dapper hydrates NULL, not a default
    }

    private static readonly DateTimeOffset T0 = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    // 3 null PublishedAt, 2 null Title, repeated values in every column. With Limit = 2 the
    // nulls land both on and across page boundaries in every direction.
    private static readonly NullSortDoc[] Rows =
    [
        Doc(1, "beta", T0.AddDays(1), "a"),
        Doc(2, null, null, "b"),
        Doc(3, "alpha", T0.AddDays(2), "a"),
        Doc(4, "beta", null, "a"),
        Doc(5, null, T0.AddDays(1), "b"),
        Doc(6, "gamma", T0.AddDays(3), "b"),
        Doc(7, "alpha", null, "a"),
        Doc(8, "delta", T0.AddDays(2), "b"),
        Doc(9, "gamma", T0.AddDays(4), "a"),
    ];

    private static NullSortDoc Doc(int seq, string? title, DateTimeOffset? at, string category) => new()
    {
        Id = Guid.Parse($"00000000-0000-0000-0000-00000000000{seq}"),
        Title = title,
        PublishedAt = at,
        Category = category,
    };

    [Theory]
    [InlineData("PublishedAt:asc")]
    [InlineData("PublishedAt:desc")]
    [InlineData("Title:asc")]
    [InlineData("Title:desc")]
    [InlineData("Category:asc,PublishedAt:desc")]
    public async Task Forward_walk_returns_every_row_once_in_order(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 20; guard++)
        {
            var r = await engine.SearchCursorAsync<NullSortDoc, Guid>(session, Q(sort, cursor));
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }

        seen.Should().Equal(await ExpectedOrder(sort));
    }

    [Theory]
    [InlineData("PublishedAt:asc")]
    [InlineData("PublishedAt:desc")]
    [InlineData("Title:asc")]
    [InlineData("Title:desc")]
    [InlineData("Category:asc,PublishedAt:desc")]
    public async Task Backward_walk_from_the_end_mirrors_forward(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var page = await engine.SearchCursorAsync<NullSortDoc, Guid>(session, Q(sort, null));
        for (var guard = 0; page.HasMore && guard < 20; guard++)
            page = await engine.SearchCursorAsync<NullSortDoc, Guid>(session, Q(sort, page.NextCursor));
        page.HasMore.Should().BeFalse();

        var seen = page.Items.Select(i => i.Id).ToList();
        for (var guard = 0; page.HasPrev && guard < 20; guard++)
        {
            page = await engine.SearchCursorAsync<NullSortDoc, Guid>(session, Q(sort, page.PrevCursor, back: true));
            seen.InsertRange(0, page.Items.Select(i => i.Id));
        }

        seen.Should().Equal(await ExpectedOrder(sort));
    }

    [Theory]
    [InlineData("Title:asc")]
    [InlineData("Title:desc")]
    public async Task Non_null_declared_column_holding_nulls_pages_without_a_400(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 20; guard++)
        {
            var r = await engine.SearchCursorAsync<NonNullDeclaredDoc, Guid>(session, new PagedQuery<NonNullDeclaredDoc, Guid>
            {
                Mode = PaginationMode.Cursor, Limit = 2, Cursor = cursor, Sort = ParseSort(sort),
            });
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }

        // DESC (NULLS FIRST) walks every row. ASC from a non-null anchor may end early at the NULLs (documented).
        seen.Should().OnlyHaveUniqueItems();
        if (sort == "Title:desc") seen.Should().Equal(await ExpectedOrder(sort));
    }

    private static List<SortClause> ParseSort(string sort) => sort.Split(',')
        .Select(part => part.Split(':'))
        .Select(p => new SortClause
        {
            Field = p[0],
            Direction = p[1] == "desc" ? SortDirection.Descending : SortDirection.Ascending,
        })
        .ToList();

    private static string Column(string field) => field switch
    {
        nameof(NullSortDoc.Title) => "title",
        nameof(NullSortDoc.PublishedAt) => "published_at",
        nameof(NullSortDoc.Category) => "category",
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    // The oracle: Postgres's own order, NULLS LAST ascending / NULLS FIRST descending, id in the last sort's direction.
    private async Task<List<Guid>> ExpectedOrder(string sort)
    {
        var clauses = ParseSort(sort);
        var order = clauses
            .Select(c => c.Direction == SortDirection.Descending
                ? $"{Column(c.Field)} DESC NULLS FIRST"
                : $"{Column(c.Field)} ASC NULLS LAST")
            .Append(clauses[^1].Direction == SortDirection.Descending ? "id DESC" : "id ASC");
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        var ids = await conn.QueryAsync<Guid>($"SELECT id FROM cursor_null_sort_docs ORDER BY {string.Join(", ", order)}");
        return ids.ToList();
    }

    private static PagedQuery<NullSortDoc, Guid> Q(string sort, string? cursor, bool back = false) => new()
    {
        CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
        Mode = PaginationMode.Cursor,
        Limit = 2,
        Cursor = cursor,
        Sort = ParseSort(sort),
    };

    private async Task<(IFerretEngine, DapperSession)> Setup()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_null_sort_docs (id uuid primary key, title text null, published_at timestamptz null, category text not null)");
            await conn.ExecuteAsync("TRUNCATE cursor_null_sort_docs");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_null_sort_docs (id, title, published_at, category) VALUES (@Id, @Title, @PublishedAt, @Category)",
                Rows);
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(NullSortDoc).Assembly));
        var sp = _sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
