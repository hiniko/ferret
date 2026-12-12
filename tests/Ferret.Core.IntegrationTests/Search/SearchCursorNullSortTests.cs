using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>Search-cursor half of the nullable-sort traversal matrix: declared placement, both directions.</summary>
[Collection("postgres")]
public class SearchCursorNullSortTests
{
    private readonly PostgresFixture _fx;

    public SearchCursorNullSortTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_nullable")]
    public sealed class LastRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public int Grp { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
        [Searchable] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "cursor_nullable")]
    public sealed class FirstRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public int Grp { get; init; }
        [Sortable(Nulls = Nulls.First)] public int? Due { get; init; }
        [Searchable] public string Body { get; init; } = "";
    }

    // Duplicate Grp and Due values and several NULL Dues, so NULLs and ties cross page boundaries.
    private static readonly (int Seq, int Grp, int? Due)[] Rows =
    [
        (1, 1, 5), (2, 1, null), (3, 2, 3), (4, 1, null), (5, 2, 4), (6, 2, null),
        (7, 1, 3), (8, 3, null), (9, 3, 2), (10, 3, 3), (11, 2, 3), (12, 1, 5),
    ];

    private static Guid IdOf(int seq) => Guid.Parse($"00000000-0000-0000-0000-{seq:D12}");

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
        var pages = 0;
        await Walk(entity, sort, limit, forward: true, (ids, hasMore) =>
        {
            seen.AddRange(ids);
            pages++;
        });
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
            ? Walk<LastRow>(sort, limit, forward, page)
            : Walk<FirstRow>(sort, limit, forward, page);

    private async Task Walk<T>(string sort, int limit, bool forward, Action<List<Guid>, bool> onPage)
        where T : class, ISearchableEntity<Guid>
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        PagedQuery<T, Guid> Q(string? cursor, bool back = false) => new()
        {
            Mode = PaginationMode.Cursor,
            Limit = limit,
            Search = "deadline",
            Cursor = cursor,
            CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
            Sort = [.. sort.Split(',').Select(s => new SortClause
            {
                Field = s[..^1],
                Direction = s[^1] == '-' ? SortDirection.Descending : SortDirection.Ascending,
            })],
        };

        var r = await engine.SearchCursorAsync<T, Guid>(session, Q(null));
        var guard = 0;
        if (forward)
        {
            while (true)
            {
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
                r = await engine.SearchCursorAsync<T, Guid>(session, Q(r.NextCursor));
                guard.Should().BeLessThan(40);
            }
            r.HasMore.Should().BeFalse();
            while (true)
            {
                onPage([.. r.Items.Select(i => i.Id)], r.HasMore);
                if (!r.HasPrev) break;
                r = await engine.SearchCursorAsync<T, Guid>(session, Q(r.PrevCursor, back: true));
                guard++.Should().BeLessThan(80);
            }
        }
    }

    // Rank ties on every row; search tiebreaks by key ascending after the sort.
    private async Task<List<Guid>> Reference(string entity, string sort)
    {
        var nulls = entity == "Last" ? "NULLS LAST" : "NULLS FIRST";
        var order = sort.Split(',').Select(s =>
        {
            var col = s[..^1].ToLowerInvariant();
            var dir = s[^1] == '-' ? "DESC" : "ASC";
            return col == "due" ? $"due {dir} {nulls}" : $"{col} {dir}";
        });
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        return [.. await conn.QueryAsync<Guid>($"SELECT id FROM cursor_nullable ORDER BY {string.Join(", ", order)}, id ASC")];
    }

    private async Task<(IFerretEngine, DapperSession)> Setup()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_nullable (id uuid primary key, grp int not null, due int null, body text not null)");
            await conn.ExecuteAsync("TRUNCATE cursor_nullable");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_nullable (id, grp, due, body) VALUES (@Id, @Grp, @Due, 'deadline item')",
                Rows.Select(r => new { Id = IdOf(r.Seq), r.Grp, r.Due }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(LastRow).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
