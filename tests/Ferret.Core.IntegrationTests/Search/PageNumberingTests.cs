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
public class PageNumberingTests
{
    private readonly PostgresFixture _fx;

    public PageNumberingTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "widgets")]
    public sealed class PagedWidget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable, Filterable, Sortable] public string Name { get; init; } = "";
        [Searchable] public string Sku { get; init; } = "";
    }

    private static readonly Guid[] Ids = Enumerable.Range(1, 5)
        .Select(i => Guid.Parse($"00000000-0000-0000-0000-00000000000{i}")).ToArray();

    [Fact]
    public async Task Page_one_is_the_first_page_and_reports_one()
    {
        var r = await Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = 1, RequestTotalCount = true });

        r.Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[1]);
        r.Page.Should().Be(1);
        r.HasPrev.Should().BeFalse();
        r.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task Null_page_is_the_first_page()
    {
        var r = await Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2 });

        r.Page.Should().Be(1);
        r.Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[1]);
    }

    [Fact]
    public async Task Page_past_the_end_is_empty_and_echoes_page()
    {
        var r = await Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = 9, RequestTotalCount = true });

        r.Items.Should().BeEmpty();
        r.TotalCount.Should().Be(5);
        r.Page.Should().Be(9);
        r.HasPrev.Should().BeTrue();
    }

    [Fact]
    public async Task Page_that_overflows_offset_math_is_rejected_not_a_500()
    {
        var act = () => Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = int.MaxValue, RequestTotalCount = true });

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("page");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Offset_limit_below_one_is_rejected(int limit)
    {
        var act = () => Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = limit });

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("limit");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Cursor_limit_below_one_is_rejected(int limit)
    {
        var act = () => RunCursor(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Cursor, Limit = limit });

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("limit");
    }

    [Fact]
    public async Task Page_below_first_is_rejected()
    {
        var act = () => Run(new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = 0 });

        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("page");
    }

    [Fact]
    public async Task Zero_based_option_keeps_today_semantics()
    {
        var r = await Run(
            new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = 0 },
            PageNumbering.ZeroBased);

        r.Items.Select(i => i.Id).Should().Equal(Ids[0], Ids[1]);
        r.Page.Should().Be(0);

        var act = () => Run(
            new PagedQuery<PagedWidget, Guid> { Mode = PaginationMode.Offset, Limit = 2, Page = -1 },
            PageNumbering.ZeroBased);
        (await act.Should().ThrowAsync<FerretQueryException>()).Which.Field.Should().Be("page");
    }

    [Fact]
    public async Task Search_path_uses_the_same_numbering()
    {
        PagedQuery<PagedWidget, Guid> Q(int page) => new()
        {
            Mode = PaginationMode.Offset, Limit = 2, Page = page, Search = "a", RequestTotalCount = true,
        };

        var p1 = await Run(Q(1));
        var p2 = await Run(Q(2));
        var p3 = await Run(Q(3));

        p2.Page.Should().Be(2);
        p2.HasPrev.Should().BeTrue();
        p2.TotalCount.Should().Be(5);
        var all = p1.Items.Concat(p2.Items).Concat(p3.Items).Select(i => i.Id).ToList();
        all.Should().HaveCount(5).And.OnlyHaveUniqueItems();
        p2.Items.Select(i => i.Id).Should().Equal(all.Skip(2).Take(2), "page 2 is the second slice, in rank order");
    }

    [Fact]
    public async Task Zero_based_search_path_page_zero_is_first()
    {
        PagedQuery<PagedWidget, Guid> Q(int page) => new()
        {
            Mode = PaginationMode.Offset, Limit = 2, Page = page, Search = "a",
        };

        var p0 = await Run(Q(0), PageNumbering.ZeroBased);
        var p1 = await Run(Q(1), PageNumbering.ZeroBased);

        p0.Page.Should().Be(0);
        p0.HasPrev.Should().BeFalse();
        p0.Items.Should().HaveCount(2);
        p1.Page.Should().Be(1);
        p1.Items.Should().HaveCount(2);
        p0.Items.Select(i => i.Id).Should().NotIntersectWith(p1.Items.Select(i => i.Id), "page 1 is the second slice");
    }

    [Fact]
    public async Task Search_page_past_the_end_keeps_total()
    {
        var r = await Run(new PagedQuery<PagedWidget, Guid>
        {
            Mode = PaginationMode.Offset, Limit = 2, Page = 9, Search = "a", RequestTotalCount = true,
        });

        r.Items.Should().BeEmpty();
        r.TotalCount.Should().Be(5);
        r.Page.Should().Be(9);
    }

    private Task<OffsetResult<PagedWidget>> Run(PagedQuery<PagedWidget, Guid> query, PageNumbering? numbering = null)
        => WithEngine((e, s) => e.SearchOffsetAsync<PagedWidget, Guid>(s, query), numbering);

    private Task<CursorResult<PagedWidget>> RunCursor(PagedQuery<PagedWidget, Guid> query)
        => WithEngine((e, s) => e.SearchCursorAsync<PagedWidget, Guid>(s, query), null);

    private async Task<TResult> WithEngine<TResult>(Func<IFerretEngine, DapperSession, Task<TResult>> call, PageNumbering? numbering)
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("TRUNCATE widgets");
            await conn.ExecuteAsync(
                "INSERT INTO widgets (id, name, sku) VALUES (@Id, @Name, @Sku)",
                Ids.Select((id, i) => new { Id = id, Name = $"Alpha {i}", Sku = $"AAA-{i}" }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o =>
        {
            o.ScanAssembly(typeof(PagedWidget).Assembly).UseTrigramSearch();
            if (numbering is { } n) o.UsePageNumbering(n);
        });
        var sp = sc.BuildServiceProvider();

        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return await call(sp.GetRequiredService<IFerretEngine>(), session);
    }
}
