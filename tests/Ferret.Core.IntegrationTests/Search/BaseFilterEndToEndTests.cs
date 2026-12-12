using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using Ferret.Abstractions.Querying;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Engine.Cursor;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// WP4: base filters (here, soft delete) apply on every search path through the real engine.
/// Each table holds 4 live and 2 soft-deleted rows, all matching "alpha". One searchable entity
/// per table (F17).
/// </summary>
[Collection("postgres")]
public class BaseFilterEndToEndTests
{
    private readonly PostgresFixture _fx;

    public BaseFilterEndToEndTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "bf_trigram_docs")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class BfTrigramDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Filterable, Sortable] public string Status { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    [SearchableEntity(Table = "bf_ft_docs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class BfFtDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
        [Filterable, Sortable] public string Status { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    // No attribute: only the app-wide soft-delete convention can hide its deleted rows.
    [SearchableEntity(Table = "bf_conv_docs")]
    public sealed class BfConvDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
        public DateTime? DeletedAt { get; init; }
    }

    [Fact]
    public async Task Offset_browse_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<BfTrigramDoc, Guid>(session, Offset<BfTrigramDoc>(search: null));

        r.Items.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task Cursor_browse_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var seen = new List<BfTrigramDoc>();
        string? cursor = null;
        do
        {
            var page = await engine.SearchCursorAsync<BfTrigramDoc, Guid>(session, new PagedQuery<BfTrigramDoc, Guid>
            {
                Mode = PaginationMode.Cursor,
                Limit = 3,
                Cursor = cursor,
            });
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        seen.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        seen.Select(d => d.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Trigram_search_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<BfTrigramDoc, Guid>(session, Offset<BfTrigramDoc>("alpha"));

        r.Items.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task FullText_search_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<BfFtDoc, Guid>(session, Offset<BfFtDoc>("alpha"));

        r.Items.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task Search_cursor_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var seen = new List<BfFtDoc>();
        string? cursor = null;
        do
        {
            var page = await engine.SearchCursorAsync<BfFtDoc, Guid>(session, new PagedQuery<BfFtDoc, Guid>
            {
                Mode = PaginationMode.Cursor,
                Search = "alpha",
                Limit = 1,
                Cursor = cursor,
            });
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        seen.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        seen.Select(d => d.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task MultiSearch_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.MultiSearchAsync(session, Multi());

        r.HitsOf<BfTrigramDoc>().Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.HitsOf<BfFtDoc>().Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
    }

    [Fact]
    public async Task DisabledBaseFilters_shows_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var r = await engine.SearchOffsetAsync<BfTrigramDoc, Guid>(session,
            Offset<BfTrigramDoc>(search: null) with { DisabledBaseFilters = ["SoftDelete"] });
        r.Items.Should().HaveCount(6);
        r.TotalCount.Should().Be(6);

        var m = await engine.MultiSearchAsync(session, Multi(disabled: ["SoftDelete"]));
        m.HitsOf<BfTrigramDoc>().Should().HaveCount(6);
        m.HitsOf<BfFtDoc>().Should().HaveCount(6);
    }

    [Fact]
    public async Task App_wide_disable_shows_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine(o => o.BaseFilters.Disable("SoftDelete"));

        var r = await engine.SearchOffsetAsync<BfFtDoc, Guid>(session, Offset<BfFtDoc>("alpha"));

        r.Items.Should().HaveCount(6);
        r.TotalCount.Should().Be(6);
    }

    [Fact]
    public async Task SoftDelete_convention_hides_soft_deleted()
    {
        await SeedAsync();
        var (engine, session) = Engine(o => o.BaseFilters.SoftDelete("DeletedAt", SoftDeleteKind.NullTimestamp));

        var r = await engine.SearchOffsetAsync<BfConvDoc, Guid>(session, Offset<BfConvDoc>("alpha"));

        r.Items.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.TotalCount.Should().Be(4);
    }

    [Fact]
    public async Task Base_filter_on_non_filterable_property_applies()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        // Both apply: the caller's Status filter and the server's DeletedAt base filter.
        var r = await engine.SearchOffsetAsync<BfTrigramDoc, Guid>(session,
            Offset<BfTrigramDoc>("alpha") with { Filter = [Filters.Eq(nameof(BfTrigramDoc.Status), "open")] });
        r.Items.Should().HaveCount(2).And.OnlyContain(d => d.DeletedAt == null && d.Status == "open");
        r.TotalCount.Should().Be(2);

        // The base filter's trust does not extend to a caller naming the same property.
        var act = () => engine.SearchOffsetAsync<BfTrigramDoc, Guid>(session,
            Offset<BfTrigramDoc>("alpha") with { Filter = [Filters.IsNull(nameof(BfTrigramDoc.DeletedAt))] });
        await act.Should().ThrowAsync<FerretQueryException>().WithMessage("*not filterable*");
    }

    [Fact]
    public async Task Authoritative_clause_on_non_filterable_field_applies_and_counts_as_filtered()
    {
        // Authoritative clauses are trusted like base filters (#35). With the base filter off,
        // only the authoritative clause can hide the deleted rows, through the full-text scope.
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = Engine(o => o.UseSourceScoping(SourceScoping.WhenFiltered));

        var r = await engine.SearchOffsetAsync<BfFtDoc, Guid>(session, Offset<BfFtDoc>("alpha") with
        {
            DisabledBaseFilters = ["SoftDelete"],
            AuthoritativeFilter = [Filters.IsNull(nameof(BfFtDoc.DeletedAt))],
        });

        r.Items.Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.TotalCount.Should().Be(4);
        capture.Statements.Should().Contain(s => s.Contains("bf_ft_docs_search"))
            .Which.Should().Contain("\"deleted_at\" IS NULL");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("alpha")]
    public async Task Cursor_fingerprint_hashes_caller_then_authoritative_then_base(string? search)
    {
        // Before #35 authoritative clauses were folded into Filter, so a cursor's fingerprint
        // hashed [caller, authoritative, base]. Keep that order so 0.3.0 cursors stay valid.
        await SeedAsync();
        var (engine, session) = Engine();
        var caller = Filters.Eq(nameof(BfTrigramDoc.Status), "open");
        var authoritative = Filters.NotNull(nameof(BfTrigramDoc.Title));
        var baseClause = Filters.IsNull(nameof(BfTrigramDoc.DeletedAt));

        var page = await engine.SearchCursorAsync<BfTrigramDoc, Guid>(session, new PagedQuery<BfTrigramDoc, Guid>
        {
            Mode = PaginationMode.Cursor,
            Search = search,
            Limit = 1,
            Filter = [caller],
            AuthoritativeFilter = [authoritative],
        });

        page.NextCursor.Should().NotBeNull();
        var expected = CursorFingerprint.Compute("bf_trigram_docs", [], [caller, authoritative, baseClause], ["id"], search);
        CursorToken.Decode(page.NextCursor!).Fingerprint.Should().Be(expected);
    }

    [Fact]
    public async Task MultiSearch_entity_filter_on_non_filterable_field_applies()
    {
        // Per-entity multi-search filters are server-only (set in code), so trusted like base
        // filters. With the base filter off, only the entity filter can hide the deleted rows.
        await SeedAsync();
        var (engine, session) = Engine();

        var built = new MultiSearchQueryBuilder()
            .Search("alpha")
            .PerEntityLimit(10)
            .Entity<BfTrigramDoc>(d => new BfTrigramDoc { Id = d.Id, DeletedAt = d.DeletedAt },
                o => o.Filter(Filters.IsNull(nameof(BfTrigramDoc.DeletedAt))))
            .Entity<BfFtDoc>(d => new BfFtDoc { Id = d.Id, DeletedAt = d.DeletedAt },
                o => o.Filter(Filters.IsNull(nameof(BfFtDoc.DeletedAt))))
            .Build();

        var r = await engine.MultiSearchAsync(session, new MultiSearchQuery
        {
            Search = built.Search,
            PerEntityLimit = built.PerEntityLimit,
            Entities = built.Entities,
            DisabledBaseFilters = ["SoftDelete"],
        });

        r.HitsOf<BfTrigramDoc>().Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
        r.HitsOf<BfFtDoc>().Should().HaveCount(4).And.OnlyContain(d => d.DeletedAt == null);
    }

    [Fact]
    public async Task MultiSearch_entity_filter_on_unmapped_property_is_a_server_fault()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var act = () => engine.MultiSearchAsync(session, new MultiSearchQueryBuilder()
            .Search("alpha")
            .Entity<BfTrigramDoc>(d => new BfTrigramDoc { Id = d.Id }, o => o.Filter(Filters.IsNull("Nope")))
            .Build());

        var ex = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        ex.Should().NotBeAssignableTo<ArgumentException>();
        ex.Message.Should().Contain("Nope");
    }

    [Fact]
    public async Task Base_filter_counts_as_filtered_under_WhenFiltered()
    {
        await SeedAsync();
        using var capture = new StatementCapture();
        var (engine, session) = Engine(o => o.UseSourceScoping(SourceScoping.WhenFiltered));

        var r = await engine.SearchOffsetAsync<BfFtDoc, Guid>(session, Offset<BfFtDoc>("alpha"));

        r.Items.Should().HaveCount(4);
        r.TotalCount.Should().Be(4);
        capture.Statements.Should().Contain(s => s.Contains("bf_ft_docs_search"))
            .Which.Should().Contain("\"deleted_at\" IS NULL");
    }

    [Fact]
    public async Task Base_filter_on_unknown_property_throws()
    {
        await SeedAsync();
        var (engine, session) = Engine(services: sc => sc.AddSingleton<IFerretBaseFilterProvider>(new UnknownPropertyProvider()));

        var act = () => engine.SearchOffsetAsync<BfConvDoc, Guid>(session, Offset<BfConvDoc>("alpha"));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Base filter 'Broken' on 'bf_conv_docs' names unknown property 'Nope'.");
    }

    private sealed class UnknownPropertyProvider : IFerretBaseFilterProvider
    {
        public IEnumerable<BaseFilter> GetBaseFilters(Type entityType) =>
            entityType == typeof(BfConvDoc) ? [new BaseFilter("Broken", [Filters.IsNull("Nope")])] : [];
    }

    private static PagedQuery<T, Guid> Offset<T>(string? search) where T : class =>
        new() { Mode = PaginationMode.Offset, Search = search, Limit = 10, RequestTotalCount = true };

    private static MultiSearchQuery Multi(IReadOnlyCollection<string>? disabled = null)
    {
        var built = new MultiSearchQueryBuilder()
            .Search("alpha")
            .PerEntityLimit(10)
            .Entity<BfTrigramDoc>(d => new BfTrigramDoc { Id = d.Id, DeletedAt = d.DeletedAt })
            .Entity<BfFtDoc>(d => new BfFtDoc { Id = d.Id, DeletedAt = d.DeletedAt })
            .Build();
        return new MultiSearchQuery
        {
            Search = built.Search,
            PerEntityLimit = built.PerEntityLimit,
            Entities = built.Entities,
            DisabledBaseFilters = disabled ?? [],
        };
    }

    private (IFerretEngine Engine, DapperSession Session) Engine(
        Action<FerretOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o =>
        {
            o.ScanAssembly(typeof(BfTrigramDoc).Assembly)
                .WithStatementLogging()
                .UseTrigramSearch()
                .UseFullTextSearch(ft => ft.DefaultConfig = "simple");
            configure?.Invoke(o);
        });
        services?.Invoke(sc);
        var sp = sc.BuildServiceProvider();
        var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());
        return (sp.GetRequiredService<IFerretEngine>(), session);
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var ftTable = FullTextSidecarNaming.TableName("bf_ft_docs", ft);
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS bf_trigram_docs, bf_ft_docs, bf_conv_docs, "{ftTable}" CASCADE;
            CREATE TABLE bf_trigram_docs (id uuid PRIMARY KEY, title text NOT NULL, status text NOT NULL, deleted_at timestamptz NULL);
            CREATE TABLE bf_ft_docs (id uuid PRIMARY KEY, body text NOT NULL, status text NOT NULL, deleted_at timestamptz NULL);
            CREATE TABLE bf_conv_docs (id uuid PRIMARY KEY, title text NOT NULL, deleted_at timestamptz NULL);
            {FullTextDdlBuilder.CreateSidecarTable(ftTable, null, "bf_ft_docs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(ftTable, null, ftCol)}
            """);

        // 4 live (2 open, 2 closed) and 2 deleted rows, all matching "alpha".
        for (var i = 1; i <= 6; i++)
        {
            var row = new
            {
                Id = Guid.NewGuid(),
                Text = $"alpha {i}",
                Status = i % 2 == 0 ? "open" : "closed",
                DeletedAt = i > 4 ? DateTime.UtcNow : (DateTime?)null,
            };
            await conn.ExecuteAsync("INSERT INTO bf_trigram_docs VALUES (@Id, @Text, @Status, @DeletedAt)", row);
            await conn.ExecuteAsync("INSERT INTO bf_ft_docs VALUES (@Id, @Text, @Status, @DeletedAt)", row);
            await conn.ExecuteAsync("INSERT INTO bf_conv_docs VALUES (@Id, @Text, @DeletedAt)", row);
        }
        await conn.ExecuteAsync(
            $"""INSERT INTO "{ftTable}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM bf_ft_docs;""");
    }
}
