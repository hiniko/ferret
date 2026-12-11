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

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// Issue #38: cursor walks over a nullable sort column must visit every row exactly once, in the
/// order of the unpaged ORDER BY (Postgres default: NULLs last ascending, first descending).
/// </summary>
[Collection("postgres")]
public class CursorNullSortTests
{
    private readonly PostgresFixture _fx;

    public CursorNullSortTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_nulls")]
    public sealed class NullRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public int? Score { get; init; }
        [Sortable] public string? Label { get; init; }
    }

    // 4 NULL scores, 3 NULL labels; duplicate scores so the second sort column decides.
    private static readonly (int Seq, int? Score, string? Label)[] Rows =
    [
        (1, 10, "b"), (2, null, "a"), (3, 20, null), (4, 10, "a"), (5, null, null), (6, 30, "c"),
        (7, 20, "b"), (8, null, "c"), (9, 10, null), (10, 40, "a"), (11, 20, "a"), (12, null, "b"),
    ];

    private static Guid IdOf(int seq) => Guid.Parse($"00000000-0000-0000-0000-{seq:D12}");

    public static TheoryData<string> Sorts => new() { "Score+", "Score-", "Score+,Label-", "Score-,Label+", "Label+", "Label-" };

    [Theory]
    [MemberData(nameof(Sorts))]
    public async Task Forward_walk_visits_every_row_once_in_order_by_order(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 20; guard++)
        {
            var r = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, cursor));
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }

        seen.Should().Equal(await ExpectedOrder(sort));
    }

    [Theory]
    [MemberData(nameof(Sorts))]
    public async Task Backward_walk_from_the_end_visits_every_row_once_in_order_by_order(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var page = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, null));
        for (var guard = 0; page.HasMore && guard < 20; guard++)
            page = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, page.NextCursor));

        var seen = page.Items.Select(i => i.Id).ToList();
        for (var guard = 0; page.HasPrev && guard < 20; guard++)
        {
            page = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, page.PrevCursor, back: true));
            seen.InsertRange(0, page.Items.Select(i => i.Id));
        }

        seen.Should().Equal(await ExpectedOrder(sort));
    }

    [Theory]
    [MemberData(nameof(Sorts))]
    public async Task Walk_from_a_cursor_anchored_on_a_null_row_continues_both_ways(string sort)
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var expected = await ExpectedOrder(sort);
        var firstField = sort.Split(',')[0][..^1];
        var nullSeqs = Rows.Where(r => (firstField == "Score" ? r.Score is null : r.Label is null))
            .Select(r => IdOf(r.Seq)).ToHashSet();
        // Anchor on the second NULL row in walk order, so rows lie on both sides of it.
        var anchorIndex = expected.Select((id, i) => (id, i)).Where(x => nullSeqs.Contains(x.id)).ElementAt(1).i;

        // Reach the anchor one row at a time, so the engine mints the NULL-valued cursor itself.
        CursorResult<NullRow>? anchorPage = null;
        string? cursor = null;
        for (var i = 0; i <= anchorIndex; i++)
        {
            anchorPage = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, cursor, limit: 1));
            cursor = anchorPage.NextCursor;
        }
        anchorPage!.Items.Single().Id.Should().Be(expected[anchorIndex]);

        var after = new List<Guid>();
        cursor = anchorPage.NextCursor;
        for (var guard = 0; guard < 20; guard++)
        {
            var r = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, cursor));
            after.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }
        after.Should().Equal(expected.Skip(anchorIndex + 1));

        var before = new List<Guid>();
        cursor = anchorPage.PrevCursor;
        for (var guard = 0; guard < 20; guard++)
        {
            var r = await engine.SearchCursorAsync<NullRow, Guid>(session, Q(sort, cursor, back: true));
            before.InsertRange(0, r.Items.Select(i => i.Id));
            if (!r.HasPrev) break;
            cursor = r.PrevCursor;
        }
        before.Should().Equal(expected.Take(anchorIndex));
    }

    private static IReadOnlyList<SortClause> ParseSort(string sort) =>
    [
        .. sort.Split(',').Select(s => new SortClause
        {
            Field = s[..^1],
            Direction = s[^1] == '-' ? SortDirection.Descending : SortDirection.Ascending,
        }),
    ];

    private static PagedQuery<NullRow, Guid> Q(string sort, string? cursor, bool back = false, int limit = 5) => new()
    {
        CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
        Mode = PaginationMode.Cursor,
        Limit = limit,
        Cursor = cursor,
        Sort = ParseSort(sort),
    };

    // The unpaged ORDER BY the walk must reproduce: the user sort plus the id tiebreaker, which
    // takes the direction of the last sort column (PagedSqlBuilder.EnsureTiebreaker).
    private async Task<List<Guid>> ExpectedOrder(string sort)
    {
        var clauses = ParseSort(sort);
        var order = string.Join(", ", clauses.Select(c =>
            $"{c.Field.ToLowerInvariant()} {(c.Direction == SortDirection.Descending ? "DESC" : "ASC")}"));
        var idDir = clauses[^1].Direction == SortDirection.Descending ? "DESC" : "ASC";
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        return [.. await conn.QueryAsync<Guid>($"SELECT id FROM cursor_nulls ORDER BY {order}, id {idDir}")];
    }

    private async Task<(IFerretEngine, DapperSession)> Setup()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_nulls (id uuid primary key, score int null, label text null)");
            await conn.ExecuteAsync("TRUNCATE cursor_nulls");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_nulls (id, score, label) VALUES (@Id, @Score, @Label)",
                Rows.Select(r => new { Id = IdOf(r.Seq), r.Score, r.Label }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(NullRow).Assembly));
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
