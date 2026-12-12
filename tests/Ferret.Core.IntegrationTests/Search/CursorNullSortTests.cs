using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Ferret.Core.IntegrationTests.Search.NullableCursorRows;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// Browse half of the nullable-sort traversal matrix: every cursor walk over a column with a declared NULL
/// placement visits each row exactly once, in the order of the unpaged <c>ORDER BY … NULLS FIRST|LAST</c>.
/// </summary>
[Collection("postgres")]
public class CursorNullSortTests
{
    private readonly PostgresFixture _fx;

    public CursorNullSortTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_nonnull")]
    public sealed class NonNullRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        // No "" initializer: Dapper leaves a NULL column at the property's default, and the anchor must see NULL.
        [Sortable] public string Title { get; init; } = null!;
    }

    public static TheoryData<string, string, int> Matrix()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var entity in new[] { "Last", "First" })
            foreach (var sort in new[] { "Due+", "Due-", "Due+,Grp-", "Grp+,Due+", "Grp-,Due-", "Grp+,Due-", "Due+,Id-" })
                foreach (var limit in new[] { 1, 3 })
                    data.Add(entity, sort, limit);
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Forward_walk_visits_every_row_once_in_reference_order(string entity, string sort, int limit)
    {
        var (engine, session) = await Setup(_fx.ConnectionString);
        await using var _ = session;
        var seen = await Forward(engine, session, entity, sort, limit, cursor: null);
        seen.Should().Equal(await Reference(entity, sort));
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Backward_walk_from_the_end_visits_every_row_once_in_reference_order(string entity, string sort, int limit)
    {
        var (engine, session) = await Setup(_fx.ConnectionString);
        await using var _ = session;

        var page = await Page(engine, session, entity, sort, limit, null, back: false);
        for (var guard = 0; page.HasMore; guard++)
        {
            guard.Should().BeLessThan(40);
            page = await Page(engine, session, entity, sort, limit, page.NextCursor, back: false);
        }

        var seen = new List<Guid>();
        for (var guard = 0; ; guard++)
        {
            guard.Should().BeLessThan(40);
            seen.InsertRange(0, page.Ids);
            if (!page.HasPrev) break;
            page = await Page(engine, session, entity, sort, limit, page.PrevCursor, back: true);
        }

        seen.Should().Equal(await Reference(entity, sort));
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Walk_from_a_null_anchor_continues_both_ways(string entity, string sort, int limit)
    {
        var expected = await Reference(entity, sort);
        var nullIds = Rows.Where(r => r.Due is null).Select(r => IdOf(r.Seq)).ToHashSet();
        // Anchor on the second NULL row in walk order, so rows lie on both sides of it.
        var anchorIndex = expected.Select((id, i) => (id, i)).Where(x => nullIds.Contains(x.id)).ElementAt(1).i;

        var (engine, session) = await Setup(_fx.ConnectionString);
        await using var _ = session;
        // Reach the anchor one row at a time, so the engine mints the NULL-valued cursor itself.
        PageResult? anchorPage = null;
        string? cursor = null;
        for (var i = 0; i <= anchorIndex; i++)
        {
            anchorPage = await Page(engine, session, entity, sort, 1, cursor, back: false);
            cursor = anchorPage.NextCursor;
        }
        anchorPage!.Ids.Should().Equal(expected[anchorIndex]);

        var after = await Forward(engine, session, entity, sort, limit, anchorPage.NextCursor);
        after.Should().Equal(expected.Skip(anchorIndex + 1));

        var before = new List<Guid>();
        cursor = anchorPage.PrevCursor;
        for (var guard = 0; ; guard++)
        {
            guard.Should().BeLessThan(40);
            var r = await Page(engine, session, entity, sort, limit, cursor, back: true);
            before.InsertRange(0, r.Ids);
            if (!r.HasPrev) break;
            cursor = r.PrevCursor;
        }
        before.Should().Equal(expected.Take(anchorIndex));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)] // only NULL Dues
    public async Task Filtered_walk_visits_every_matching_row_once(int grp)
    {
        var (engine, session) = await Setup(_fx.ConnectionString);
        await using var _ = session;
        PagedQuery<LastRow, Guid> Q(string? cursor) => new()
        {
            Mode = PaginationMode.Cursor,
            Limit = 1,
            Cursor = cursor,
            Sort = ParseSort("Due+"),
            Filter = [new FilterClause { Field = "Grp", Operator = FilterOperator.Equals, Value = grp.ToString() }],
        };

        var seen = new List<Guid>();
        var r = await engine.SearchCursorAsync<LastRow, Guid>(session, Q(null));
        for (var guard = 0; ; guard++)
        {
            guard.Should().BeLessThan(40);
            r.Items.Should().NotBeEmpty("a walk never requests a page past the last row");
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            r = await engine.SearchCursorAsync<LastRow, Guid>(session, Q(r.NextCursor));
        }

        seen.Should().Equal(await ReferenceOrder(_fx.ConnectionString, "Last", "Due+", "ASC", where: $"grp = {grp}"));
    }

    [Fact]
    public async Task Cursor_issued_under_another_Nulls_placement_is_InvalidCursor()
    {
        var (engine, session) = await Setup(_fx.ConnectionString);
        await using var _ = session;

        var last = await Page(engine, session, "Last", "Due+", 3, null, back: false);
        var act = () => Page(engine, session, "First", "Due+", 3, last.NextCursor, back: false);
        var ex = (await act.Should().ThrowAsync<InvalidCursorException>()).Which;
        ex.Fault.Kind.Should().Be(FerretFaultKind.InvalidCursor);
    }

    [Fact]
    public async Task Null_anchor_on_a_non_null_declared_column_is_InvalidCursor()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("CREATE TABLE IF NOT EXISTS cursor_nonnull (id uuid primary key, title text null)");
            await conn.ExecuteAsync("TRUNCATE cursor_nonnull");
            await conn.ExecuteAsync("INSERT INTO cursor_nonnull (id, title) VALUES (@Id, @Title)",
                new[] { (1, "a"), (2, "b"), (3, "c"), (4, (string?)null) }.Select(r => new { Id = IdOf(r.Item1), Title = r.Item2 }));
        }
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(NonNullRow).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        var engine = sp.GetRequiredService<IFerretEngine>();
        PagedQuery<NonNullRow, Guid> Q(string? cursor) => new()
        {
            Mode = PaginationMode.Cursor,
            Limit = 1,
            Cursor = cursor,
            Sort = ParseSort("Title-"),
        };

        // A forward keyset can never reach a NULL on a column it believes non-null, so the walk meets the
        // NULL row where Postgres puts it unasked: first, descending, on the first page.
        var first = await engine.SearchCursorAsync<NonNullRow, Guid>(session, Q(null));
        first.Items.Should().ContainSingle().Which.Id.Should().Be(IdOf(4));

        var act = () => engine.SearchCursorAsync<NonNullRow, Guid>(session, Q(first.NextCursor));
        var ex = (await act.Should().ThrowAsync<InvalidCursorException>()).Which;
        ex.Fault.Kind.Should().Be(FerretFaultKind.InvalidCursor);
        ex.Parameter.Should().Be("after");
    }

    private sealed record PageResult(List<Guid> Ids, bool HasMore, bool HasPrev, string? NextCursor, string? PrevCursor);

    // Every page a walk visits holds rows: a walk stops on HasMore/HasPrev false, so an empty page would mean
    // the previous page claimed more rows than there were.
    private static async Task<PageResult> Page(
        IFerretEngine engine, DapperSession session, string entity, string sort, int limit, string? cursor, bool back)
    {
        PageResult page;
        if (entity == "Last")
        {
            var r = await engine.SearchCursorAsync<LastRow, Guid>(session, Q<LastRow>(sort, limit, cursor, back));
            page = new([.. r.Items.Select(i => i.Id)], r.HasMore, r.HasPrev, r.NextCursor, r.PrevCursor);
        }
        else
        {
            var f = await engine.SearchCursorAsync<FirstRow, Guid>(session, Q<FirstRow>(sort, limit, cursor, back));
            page = new([.. f.Items.Select(i => i.Id)], f.HasMore, f.HasPrev, f.NextCursor, f.PrevCursor);
        }
        page.Ids.Should().NotBeEmpty("a walk never requests a page past the last row");
        return page;
    }

    private static PagedQuery<T, Guid> Q<T>(string sort, int limit, string? cursor, bool back) where T : class => new()
    {
        CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
        Mode = PaginationMode.Cursor,
        Limit = limit,
        Cursor = cursor,
        Sort = ParseSort(sort),
    };

    // Walks forward from cursor to the end; HasMore is true on every page but the last.
    private static async Task<List<Guid>> Forward(
        IFerretEngine engine, DapperSession session, string entity, string sort, int limit, string? cursor)
    {
        var seen = new List<Guid>();
        for (var guard = 0; ; guard++)
        {
            guard.Should().BeLessThan(40);
            var r = await Page(engine, session, entity, sort, limit, cursor, back: false);
            seen.AddRange(r.Ids);
            if (!r.HasMore) return seen;
            cursor = r.NextCursor;
        }
    }

    // Browse tiebreaks by key in the last sort clause's direction (PagedSqlBuilder.EnsureTiebreaker).
    private Task<List<Guid>> Reference(string entity, string sort) =>
        ReferenceOrder(_fx.ConnectionString, entity, sort, sort.EndsWith('-') ? "DESC" : "ASC");
}
