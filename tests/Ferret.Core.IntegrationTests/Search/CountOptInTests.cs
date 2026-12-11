using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Configuration;
using Ferret.Abstractions.Models;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

[Collection("postgres")]
public class CountOptInTests
{
    private readonly PostgresFixture _fx;

    public CountOptInTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "count_trgm_docs")]
    public sealed class CountTrgmDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable, Filterable, Sortable] public string Name { get; init; } = "";
    }

    [SearchableEntity(Table = "count_ft_docs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class CountFtDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    private static PagedQuery<CountTrgmDoc, Guid> Q(int page, bool count = false) => new()
    {
        Mode = PaginationMode.Offset, Limit = 2, Page = page, RequestTotalCount = count,
    };

    [Fact]
    public async Task Listing_is_uncounted_by_default()
    {
        var (r, _) = await Run(Q(1));

        r.Items.Should().HaveCount(2);
        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task Listing_exact_last_page_has_no_more()
    {
        var (r, _) = await Run(Q(2));

        r.Items.Should().HaveCount(2);
        r.HasMore.Should().BeFalse();
        r.HasPrev.Should().BeTrue();
    }

    [Fact]
    public async Task Listing_counts_on_request()
    {
        var (p1, _) = await Run(Q(1, count: true));
        var (p2, _) = await Run(Q(2, count: true));

        p1.TotalCount.Should().Be(4);
        p1.HasMore.Should().BeTrue();
        p2.TotalCount.Should().Be(4);
        p2.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Listing_past_end_uncounted_runs_one_query()
    {
        var (r, statements) = await Run(Q(5));

        r.Items.Should().BeEmpty();
        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeFalse();
        r.HasPrev.Should().BeTrue();
        statements.Where(s => s.Contains("count_trgm_docs")).Should().HaveCount(1);
    }

    [Fact]
    public async Task Listing_past_end_counted_keeps_total()
    {
        var (r, _) = await Run(Q(5, count: true));

        r.Items.Should().BeEmpty();
        r.TotalCount.Should().Be(4);
    }

    private static PagedQuery<CountTrgmDoc, Guid> TrgmQ(int page, bool count = false) => new()
    {
        Mode = PaginationMode.Offset, Search = "alpha", Limit = 2, Page = page, RequestTotalCount = count,
    };

    [Fact]
    public async Task Trigram_is_uncounted_by_default()
    {
        var (r, _) = await Run(TrgmQ(1));

        r.Items.Should().HaveCount(2);
        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task Trigram_exact_last_page_has_no_more()
    {
        var (r, _) = await Run(TrgmQ(2));

        r.Items.Should().HaveCount(2);
        r.HasMore.Should().BeFalse();
        r.HasPrev.Should().BeTrue();
    }

    [Fact]
    public async Task Trigram_counts_on_request()
    {
        var (r, _) = await Run(TrgmQ(1, count: true));

        r.TotalCount.Should().Be(4);
        r.HasMore.Should().BeTrue();
    }

    private static PagedQuery<CountFtDoc, Guid> FtQ(int page, bool count = false) => new()
    {
        Mode = PaginationMode.Offset, Search = "alpha", Limit = 2, Page = page, RequestTotalCount = count,
    };

    [Fact]
    public async Task FullText_is_uncounted_by_default()
    {
        var r = await RunFt(FtQ(1));

        r.Items.Should().HaveCount(2);
        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task FullText_exact_last_page_has_no_more()
    {
        var r = await RunFt(FtQ(2));

        r.Items.Should().HaveCount(2);
        r.HasMore.Should().BeFalse();
        r.HasPrev.Should().BeTrue();
    }

    [Fact]
    public async Task FullText_counts_on_request()
    {
        var r = await RunFt(FtQ(1, count: true));

        r.TotalCount.Should().Be(4);
        r.HasMore.Should().BeTrue();
    }

    private async Task<OffsetResult<CountFtDoc>> RunFt(PagedQuery<CountFtDoc, Guid> query)
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var ftTable = FullTextSidecarNaming.TableName("count_ft_docs", ft);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);

        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync($"""
                DROP TABLE IF EXISTS count_ft_docs, "{ftTable}" CASCADE;
                CREATE TABLE count_ft_docs (id uuid PRIMARY KEY, body text NOT NULL);
                {FullTextDdlBuilder.CreateSidecarTable(ftTable, null, "count_ft_docs", null, "id", "uuid")}
                {FullTextDdlBuilder.AddGroupColumn(ftTable, null, ftCol)}
                """);
            await conn.ExecuteAsync(
                "INSERT INTO count_ft_docs (id, body) VALUES (@Id, @Body)",
                Enumerable.Range(0, 4).Select(i => new { Id = Guid.NewGuid(), Body = $"alpha {i}" }));
            await conn.ExecuteAsync(
                $"""INSERT INTO "{ftTable}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM count_ft_docs;""");
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(CountFtDoc).Assembly).UseTrigramSearch()
            .UseFullTextSearch(f => f.DefaultConfig = "simple"));
        var sp = sc.BuildServiceProvider();

        await using var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<CountFtDoc, Guid>(session, query);
    }

    private async Task<(OffsetResult<CountTrgmDoc> Result, IReadOnlyList<string> Statements)> Run(PagedQuery<CountTrgmDoc, Guid> query)
    {
        await using (var conn = new NpgsqlConnection(_fx.ConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("""
                DROP TABLE IF EXISTS count_trgm_docs;
                CREATE TABLE count_trgm_docs (id uuid PRIMARY KEY, name text NOT NULL);
                """);
            await conn.ExecuteAsync(
                "INSERT INTO count_trgm_docs (id, name) VALUES (@Id, @Name)",
                Enumerable.Range(0, 4).Select(i => new { Id = Guid.NewGuid(), Name = $"Alpha {i}" }));
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(CountTrgmDoc).Assembly).WithStatementLogging().UseTrigramSearch());
        var sp = sc.BuildServiceProvider();

        using var capture = new StatementCapture();
        await using var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        var result = await sp.GetRequiredService<IFerretEngine>().SearchOffsetAsync<CountTrgmDoc, Guid>(session, query);
        return (result, capture.Statements);
    }
}
