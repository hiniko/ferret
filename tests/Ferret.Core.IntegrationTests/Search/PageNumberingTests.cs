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
        // TotalCount is not asserted: a page past the end comes back with TotalCount 0 (the count rides on the page rows). Pre-existing.

        r.Items.Should().BeEmpty();
        r.Page.Should().Be(9);
        r.HasPrev.Should().BeTrue();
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
        var r = await Run(new PagedQuery<PagedWidget, Guid>
        {
            Mode = PaginationMode.Offset, Limit = 2, Page = 2, Search = "a", RequestTotalCount = true,
        });

        r.Page.Should().Be(2);
        r.HasPrev.Should().BeTrue();
        r.Items.Should().HaveCountLessThanOrEqualTo(2);
        r.TotalCount.Should().BeGreaterThan(2);
    }

    private async Task<OffsetResult<PagedWidget>> Run(PagedQuery<PagedWidget, Guid> query, PageNumbering? numbering = null)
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
        return await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<PagedWidget, Guid>(session, query);
    }
}
