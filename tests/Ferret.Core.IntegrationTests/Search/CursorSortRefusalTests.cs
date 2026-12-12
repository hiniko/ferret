using System.Data.Common;
using System.Text.Json;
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

[Collection("postgres")]
public class CursorSortRefusalTests
{
    private readonly PostgresFixture _fx;

    public CursorSortRefusalTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_refusal")]
    public sealed class RefusalRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public int? Score { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
        [Sortable(Nulls = Nulls.First)] public string? Label { get; init; }
        [Sortable(Nulls = Nulls.Last)] public string Code { get; init; } = "";
        [Searchable] public string Body { get; init; } = "";
    }

    private static readonly (int Seq, int? Score, int? Due, string? Label)[] Rows =
    [
        (1, 10, 5, "b"), (2, null, null, "a"), (3, 20, 3, null), (4, 10, null, "a"), (5, null, 4, null), (6, 30, 5, "c"),
        (7, 20, null, "b"), (8, null, 1, "c"), (9, 10, 2, null), (10, 40, null, "a"), (11, 20, 3, "a"), (12, null, 6, "b"),
    ];

    private static Guid IdOf(int seq) => Guid.Parse($"00000000-0000-0000-0000-{seq:D12}");

    private static IReadOnlyList<SortClause> ParseSort(string sort) =>
    [
        .. sort.Split(',').Select(s => new SortClause
        {
            Field = s[..^1],
            Direction = s[^1] == '-' ? SortDirection.Descending : SortDirection.Ascending,
        }),
    ];

    private static PagedQuery<RefusalRow, Guid> Q(string sort, PaginationMode mode = PaginationMode.Cursor,
        string? cursor = null, string? search = null) => new()
    {
        Mode = mode,
        Limit = 5,
        Cursor = cursor,
        Search = search,
        Sort = ParseSort(sort),
        WireFieldName = p => JsonNamingPolicy.SnakeCaseLower.ConvertName(p),
    };

    private static readonly FerretFault ScoreFault =
        new("sort", "score", FerretFaultKind.NotCursorSortable, null, "cannot order a cursor page");

    [Fact]
    public async Task Nullable_column_without_Nulls_cannot_order_a_cursor_page()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var ex = (await FluentActions.Awaiting(() => engine.SearchCursorAsync<RefusalRow, Guid>(session, Q("Score+")))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        ex.Fault.Should().Be(ScoreFault);
        ex.Message.Should().Be("score: cannot order a cursor page");
    }

    [Fact]
    public async Task Second_nullable_column_cannot_order_a_cursor_page()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var ex = (await FluentActions.Awaiting(() => engine.SearchCursorAsync<RefusalRow, Guid>(session, Q("Due+,Label+")))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        ex.Fault.Field.Should().Be("label");
        ex.Fault.Kind.Should().Be(FerretFaultKind.NotCursorSortable);
    }

    [Fact]
    public async Task Search_cursor_applies_the_same_rule()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var ex = (await FluentActions.Awaiting(() => engine.SearchCursorAsync<RefusalRow, Guid>(session, Q("Score+", search: "x")))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        ex.Fault.Should().Be(ScoreFault);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("x")]
    public async Task Refused_sort_wins_over_a_stale_cursor(string? search)
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var ex = (await FluentActions.Awaiting(() => engine.SearchCursorAsync<RefusalRow, Guid>(
                session, Q("Score+", cursor: "not-a-token", search: search)))
            .Should().ThrowAsync<FerretQueryException>()).Which;
        ex.Fault.Kind.Should().Be(FerretFaultKind.NotCursorSortable);
    }

    [Fact]
    public async Task Offset_paging_still_sorts_on_a_nullable_column_without_Nulls()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<RefusalRow, Guid>(session, Q("Score+", PaginationMode.Offset));
        r.Items.Select(i => i.Id).Should().Equal(await Ids("score ASC, id ASC", 5));
    }

    [Fact]
    public async Task Offset_paging_honours_declared_placement()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var r = await engine.SearchOffsetAsync<RefusalRow, Guid>(session, Q("Due-", PaginationMode.Offset));
        r.Items.Select(i => i.Id).Should().Equal(await Ids("due DESC NULLS LAST, id ASC", 5));
    }

    [Fact]
    public async Task Nulls_on_a_non_null_column_is_ignored()
    {
        var (engine, session) = await Setup();
        await using var _ = session;

        var r = await engine.SearchCursorAsync<RefusalRow, Guid>(session, Q("Code+"));
        r.Items.Should().HaveCount(5);
    }

    private async Task<List<Guid>> Ids(string order, int take)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        return [.. await conn.QueryAsync<Guid>($"SELECT id FROM cursor_refusal ORDER BY {order} LIMIT {take}")];
    }

    private async Task<(IFerretEngine, DapperSession)> Setup()
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS cursor_refusal (id uuid primary key, score int null, due int null, label text null, code text not null, body text not null default 'x')");
            await conn.ExecuteAsync("TRUNCATE cursor_refusal");
            await conn.ExecuteAsync(
                "INSERT INTO cursor_refusal (id, score, due, label, code) VALUES (@Id, @Score, @Due, @Label, @Code)",
                Rows.Select(r => new { Id = IdOf(r.Seq), r.Score, r.Due, r.Label, Code = $"c{r.Seq:D2}" }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(RefusalRow).Assembly).UseTrigramSearch());
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }
}
