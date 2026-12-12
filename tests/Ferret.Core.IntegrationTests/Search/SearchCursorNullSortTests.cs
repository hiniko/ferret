using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>Search-cursor half of the nullable-sort traversal matrix: declared placement, both directions.</summary>
[Collection("postgres")]
public class SearchCursorNullSortTests
{
    private readonly PostgresFixture _fx;

    public SearchCursorNullSortTests(PostgresFixture fx) => _fx = fx;

    public static TheoryData<string, string, int> Matrix()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var entity in new[] { "Last", "First" })
            foreach (var sort in new[] { "Due+", "Due-", "Grp+,Due+", "Grp-,Due-", "Grp+,Due-", "Due+,Grp-" })
                foreach (var limit in new[] { 1, 3 })
                    data.Add(entity, sort, limit);
        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Forward_walk_visits_every_row_once_in_reference_order(string entity, string sort, int limit)
    {
        var seen = new List<Guid>();
        await Walk(entity, sort, limit, forward: true, (ids, _) => seen.AddRange(ids));
        seen.Should().Equal(await Reference(entity, sort));
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Backward_walk_from_the_last_page_visits_every_row_once(string entity, string sort, int limit)
    {
        var seen = new List<Guid>();
        await Walk(entity, sort, limit, forward: false, (ids, _) => seen.InsertRange(0, ids));
        seen.Should().Equal(await Reference(entity, sort));
    }

    private Task Walk(string entity, string sort, int limit, bool forward, Action<List<Guid>, bool> page) =>
        entity == "Last"
            ? Walk<NullableCursorRows.LastRow>(sort, limit, forward, page)
            : Walk<NullableCursorRows.FirstRow>(sort, limit, forward, page);

    private async Task Walk<T>(string sort, int limit, bool forward, Action<List<Guid>, bool> onPage)
        where T : class, ISearchableEntity<Guid>
    {
        var (engine, session) = await NullableCursorRows.Setup(_fx.ConnectionString);
        await using var _ = session;

        PagedQuery<T, Guid> Q(string? cursor, bool back = false) => new()
        {
            Mode = PaginationMode.Cursor,
            Limit = limit,
            Search = "deadline",
            Cursor = cursor,
            CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
            Sort = NullableCursorRows.ParseSort(sort),
        };

        var r = await engine.SearchCursorAsync<T, Guid>(session, Q(null));
        var guard = 0;
        if (forward)
        {
            while (true)
            {
                r.Items.Should().NotBeEmpty("a walk never requests a page past the last row");
                onPage([.. r.Items.Select(i => i.Id)], r.HasMore);
                if (!r.HasMore) { r.NextCursor.Should().BeNull(); break; }
                r = await engine.SearchCursorAsync<T, Guid>(session, Q(r.NextCursor));
                guard++.Should().BeLessThan(40);
            }
        }
        else
        {
            for (; r.HasMore; guard++)
            {
                r.Items.Should().NotBeEmpty("a walk never requests a page past the last row");
                r = await engine.SearchCursorAsync<T, Guid>(session, Q(r.NextCursor));
                guard.Should().BeLessThan(40);
            }
            r.HasMore.Should().BeFalse();
            while (true)
            {
                r.Items.Should().NotBeEmpty("a walk never requests a page past the last row");
                onPage([.. r.Items.Select(i => i.Id)], r.HasMore);
                if (!r.HasPrev) break;
                r = await engine.SearchCursorAsync<T, Guid>(session, Q(r.PrevCursor, back: true));
                guard++.Should().BeLessThan(80);
            }
        }
    }

    // Rank ties on every row; search tiebreaks by key ascending after the sort.
    private Task<List<Guid>> Reference(string entity, string sort) =>
        NullableCursorRows.ReferenceOrder(_fx.ConnectionString, entity, sort, "ASC");
}
