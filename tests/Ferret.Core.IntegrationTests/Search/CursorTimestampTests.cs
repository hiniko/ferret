using System.Data.Common;
using System.Globalization;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Models;
using Ferret.Core.Engine.Cursor;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

[Collection("postgres")]
public class CursorTimestampTests
{
    private readonly PostgresFixture _fx;

    public CursorTimestampTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_events")]
    public sealed class CursorEvent : ISearchableEntity<Guid>
    {
        [Sortable] public Guid Id { get; init; }
        [Sortable] public DateTimeOffset CreatedAt { get; init; }
        [Filterable] public Guid TenantId { get; init; }
    }

    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // 4 rows share one second (differ in ms); 2 pairs of rows share an exact timestamp.
    private static readonly (int Seq, DateTimeOffset At)[] Rows =
    [
        (1, T0.AddMilliseconds(100)), (2, T0.AddMilliseconds(200)), (3, T0.AddMilliseconds(300)),
        (4, T0.AddMilliseconds(400)), (5, T0.AddSeconds(-5)), (6, T0.AddSeconds(5)), (7, T0.AddSeconds(9)),
        (8, T0.AddSeconds(-5)), (9, T0.AddSeconds(-5)), // identical created_at: the tie-breaker decides
    ];

    private static Guid IdOf(int seq) => Guid.Parse($"00000000-0000-0000-0000-00000000000{seq}");

    [Fact]
    public async Task Cursor_walk_sorted_by_timestamptz_returns_every_row_once()
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var seen = new List<Guid>();
            string? cursor = null;
            for (var guard = 0; guard < 10; guard++)
            {
                var r = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(cursor));
                seen.AddRange(r.Items.Select(i => i.Id));
                if (!r.HasMore) break;
                cursor = r.NextCursor;
            }

            var expected = Rows.OrderByDescending(x => x.At).ThenByDescending(x => x.Seq).Select(x => IdOf(x.Seq));
            seen.Should().Equal(expected);
        }
        finally { CultureInfo.CurrentCulture = prev; }
    }

    [Fact]
    public async Task Cursor_walk_backward_from_the_end_returns_the_same_order()
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var page = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(null));
        while (page.HasMore)
            page = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(page.NextCursor));

        var seen = page.Items.Select(i => i.Id).ToList();
        while (page.HasPrev)
        {
            page = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(page.PrevCursor, back: true));
            seen.InsertRange(0, page.Items.Select(i => i.Id));
        }

        seen.Should().Equal(Rows.OrderByDescending(x => x.At).ThenByDescending(x => x.Seq).Select(x => IdOf(x.Seq)));
    }

    [Fact]
    public async Task Cursor_walk_with_key_column_in_sort_returns_every_row_once()
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var seen = new List<Guid>();
        string? cursor = null;
        for (var guard = 0; guard < 20; guard++)
        {
            var q = Q(cursor) with
            {
                Sort =
                [
                    new SortClause { Field = nameof(CursorEvent.Id), Direction = SortDirection.Ascending },
                    new SortClause { Field = nameof(CursorEvent.CreatedAt), Direction = SortDirection.Ascending },
                ],
            };
            var r = await engine.SearchCursorAsync<CursorEvent, Guid>(session, q);
            seen.AddRange(r.Items.Select(i => i.Id));
            if (!r.HasMore) break;
            cursor = r.NextCursor;
        }

        seen.Should().Equal(Rows.OrderBy(x => x.Seq).Select(x => IdOf(x.Seq)));
    }

    [Fact]
    public async Task Cursor_sort_on_unknown_or_non_sortable_field_is_a_query_fault()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        foreach (var field in new[] { "Nope", nameof(CursorEvent.TenantId) })
        {
            var q = Q(null) with { Sort = [new SortClause { Field = field, Direction = SortDirection.Ascending }] };
            var act = () => engine.SearchCursorAsync<CursorEvent, Guid>(session, q);
            (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be(field);
        }
    }

    [Fact]
    public async Task Cursor_minted_for_one_filter_value_is_rejected_for_another()
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var first = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(null, TenantA));
        first.NextCursor.Should().NotBeNull();

        var act = () => engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(first.NextCursor, TenantB));

        await act.Should().ThrowAsync<InvalidCursorException>();
    }

    [Fact]
    public async Task Forged_cursor_with_bad_sort_value_is_invalid_cursor()
    {
        var (engine, session) = await Setup();
        await using var _ = session;
        var first = await engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(null));
        var p = CursorToken.Decode(first.NextCursor!);
        var forged = CursorToken.Encode(p with { SortKeys = ["not-a-date"] });

        var act = () => engine.SearchCursorAsync<CursorEvent, Guid>(session, Q(forged));

        await act.Should().ThrowAsync<InvalidCursorException>();
    }

    private static PagedQuery<CursorEvent, Guid> Q(string? cursor, Guid? tenant = null, bool back = false) => new()
    {
        CursorDirection = back ? CursorDirection.Backward : CursorDirection.None,
        Mode = PaginationMode.Cursor,
        Limit = 2,
        Cursor = cursor,
        Sort = [new SortClause { Field = nameof(CursorEvent.CreatedAt), Direction = SortDirection.Descending }],
        AuthoritativeFilter = [Filters.Eq(nameof(CursorEvent.TenantId), tenant ?? TenantA)],
    };

    private async Task<(IFerretEngine, DapperSession)> Setup()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_events (id uuid primary key, tenant_id uuid not null, created_at timestamptz not null)");
            await conn.ExecuteAsync("TRUNCATE cursor_events");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_events (id, tenant_id, created_at) VALUES (@Id, @T, @At)",
                Rows.Select(r => new { Id = IdOf(r.Seq), T = TenantA, r.At }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(CursorEvent).Assembly));
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
