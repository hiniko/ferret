using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>Multi-search accepts hybrid (trigram + full-text) entities; vector arms stay rejected.</summary>
[Collection("postgres")]
public class MultiSearchHybridEndToEndTests
{
    private readonly PostgresFixture _fx;

    public MultiSearchHybridEndToEndTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "msh_hybrid")]
    [SearchGroup("content", FullTextConfig = "simple")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class HybridDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public string Category { get; init; } = "";
        public DateTimeOffset? DeletedAt { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    // Single key whose column is not "id": the full-text arm must not alias it differently from the others.
    [SearchableEntity(Table = "msh_keyed", KeyProperty = nameof(AuthorId))]
    [SearchGroup("content", FullTextConfig = "simple")]
    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    public sealed class KeyedHybridDoc
    {
        public Guid AuthorId { get; init; }
        public DateTimeOffset? DeletedAt { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "msh_trigram")]
    public sealed class TrigramDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Title { get; init; } = "";
    }

    [SearchableEntity(Table = "msh_ft")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class FullTextDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "msh_hybrid_vec")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class HybridVectorDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
    }

    [Fact]
    public async Task Hybrid_entity_joins_trigram_and_fulltext_entities()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var result = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(10)
            .Entity<HybridDoc>(d => new HybridDoc { Id = d.Id, Title = d.Title })
            .Entity<TrigramDoc>(d => new TrigramDoc { Title = d.Title })
            .Entity<FullTextDoc>(d => new FullTextDoc { Body = d.Body }));

        result.Groups.Select(g => g.EntityType).Should().Equal("msh_hybrid", "msh_trigram", "msh_ft");
        result.HitsOf<HybridDoc>().Should().NotBeEmpty();
        result.HitsOf<TrigramDoc>().Should().NotBeEmpty();
        result.HitsOf<FullTextDoc>().Should().NotBeEmpty();
    }

    [Fact]
    public async Task Hybrid_arm_order_matches_single_entity_hybrid_search()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var multi = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(10)
            .Entity<HybridDoc>(d => new HybridDoc { Id = d.Id }));
        var single = await engine.SearchOffsetAsync<HybridDoc, Guid>(session, new PagedQuery<HybridDoc, Guid>
        {
            Search = "report",
            Limit = 10,
        });

        single.Items.Should().HaveCountGreaterThan(1);
        multi.HitsOf<HybridDoc>().Select(h => h.Id).Should().Equal(single.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Base_and_per_entity_filters_restrict_the_hybrid_arm_before_top_k()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        // The soft-deleted row would otherwise be the best match; the base filter drops it.
        var baseOnly = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(1)
            .Entity<HybridDoc>(d => new HybridDoc { Id = d.Id, Title = d.Title }));
        baseOnly.HitsOf<HybridDoc>().Should().ContainSingle().Which.Title.Should().NotBe("report deleted");

        // Category 'rare' ranks below the PerEntityLimit(1) cut, so a post-top-k filter would leave it empty.
        var filtered = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(1)
            .Entity<HybridDoc>(d => new HybridDoc { Title = d.Title },
                o => o.Filter(new FilterClause { Field = "Category", Operator = FilterOperator.Equals, Value = "rare" })));
        filtered.HitsOf<HybridDoc>().Should().ContainSingle().Which.Title.Should().Be("quarterly report rare");
    }

    [Fact]
    public async Task Hybrid_entity_with_vector_backend_is_rejected()
    {
        var (engine, session) = Engine();

        await FluentActions.Awaiting(() => engine.MultiSearchAsync(session, q => q
                .Search("report")
                .Entity<HybridVectorDoc>(d => new HybridVectorDoc { Title = d.Title })))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*msh_hybrid_vec*");
    }

    [Fact]
    public async Task Hybrid_entity_with_non_id_key_column_searches_single_and_multi()
    {
        await SeedAsync();
        var (engine, session) = Engine();

        var single = await engine.SearchOffsetAsync<KeyedHybridDoc, Guid>(session,
            new PagedQuery<KeyedHybridDoc, Guid> { Search = "report", Limit = 10 });
        var multi = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(10)
            .Entity<KeyedHybridDoc>(d => new KeyedHybridDoc { AuthorId = d.AuthorId }));

        single.Items.Should().HaveCount(2);
        multi.HitsOf<KeyedHybridDoc>().Select(h => h.AuthorId).Should().Equal(single.Items.Select(i => i.AuthorId));
    }

    [Fact]
    public async Task Hybrid_arm_applies_base_filter_under_when_filtered_scoping()
    {
        await SeedAsync();
        var (engine, session) = Engine(SourceScoping.WhenFiltered);

        var result = await engine.MultiSearchAsync(session, q => q
            .Search("report")
            .PerEntityLimit(1)
            .Entity<HybridDoc>(d => new HybridDoc { Title = d.Title }));

        result.HitsOf<HybridDoc>().Should().ContainSingle().Which.Title.Should().NotBe("report deleted");
    }

    private (IFerretEngine Engine, DapperSession Session) Engine(SourceScoping scoping = SourceScoping.Always)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o
            .ScanAssembly(typeof(HybridDoc).Assembly)
            .UseSourceScoping(scoping)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseHybridSearch(_ => { }));
        var sp = sc.BuildServiceProvider();
        return (sp.GetRequiredService<IFerretEngine>(),
            new DapperSession(ct => Task.FromResult<DbConnection>(new NpgsqlConnection(_fx.ConnectionString)),
                sp.GetRequiredService<ISqlDialect>()));
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);
        string Side(string table) => FullTextSidecarNaming.TableName(table, ft);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS msh_hybrid, msh_keyed, msh_trigram, msh_ft CASCADE;
            DROP TABLE IF EXISTS "{Side("msh_hybrid")}", "{Side("msh_keyed")}", "{Side("msh_ft")}" CASCADE;
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE TABLE msh_hybrid (id uuid PRIMARY KEY, category text NOT NULL, deleted_at timestamptz NULL,
                title text NOT NULL, body text NOT NULL);
            CREATE TABLE msh_keyed (author_id uuid PRIMARY KEY, deleted_at timestamptz NULL, title text NOT NULL, body text NOT NULL);
            CREATE TABLE msh_trigram (id uuid PRIMARY KEY, title text NOT NULL);
            CREATE TABLE msh_ft (id uuid PRIMARY KEY, body text NOT NULL);
            {FullTextDdlBuilder.CreateSidecarTable(Side("msh_hybrid"), null, "msh_hybrid", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Side("msh_hybrid"), null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(Side("msh_keyed"), null, "msh_keyed", null, "author_id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Side("msh_keyed"), null, ftCol)}
            {FullTextDdlBuilder.CreateSidecarTable(Side("msh_ft"), null, "msh_ft", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(Side("msh_ft"), null, ftCol)}
            """);

        // Best matches first: the soft-deleted row, then the plain ones; 'rare' is the weakest.
        var hybrid = new[]
        {
            (Title: "report deleted", Body: "report report report", Category: "x", Deleted: true),
            (Title: "report", Body: "report report", Category: "x", Deleted: false),
            (Title: "monthly report summary", Body: "report", Category: "x", Deleted: false),
            (Title: "quarterly report rare", Body: "figures and a report", Category: "rare", Deleted: false),
        };
        foreach (var h in hybrid)
        {
            await conn.ExecuteAsync(
                "INSERT INTO msh_hybrid VALUES (@id, @c, CASE WHEN @d THEN now() END, @t, @b)",
                new { id = Guid.NewGuid(), c = h.Category, d = h.Deleted, t = h.Title, b = h.Body });
        }
        await conn.ExecuteAsync("""
            INSERT INTO msh_keyed VALUES (gen_random_uuid(), NULL, 'report', 'report report');
            INSERT INTO msh_keyed VALUES (gen_random_uuid(), NULL, 'weekly report', 'report');
            INSERT INTO msh_keyed VALUES (gen_random_uuid(), now(), 'report', 'report report report');
            """);
        await conn.ExecuteAsync("INSERT INTO msh_trigram VALUES (@id, 'report card')", new { id = Guid.NewGuid() });
        await conn.ExecuteAsync("INSERT INTO msh_ft VALUES (@id, 'the annual report')", new { id = Guid.NewGuid() });
        await conn.ExecuteAsync($"""
            INSERT INTO "{Side("msh_hybrid")}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM msh_hybrid;
            INSERT INTO "{Side("msh_keyed")}" (author_id, "{ftCol}") SELECT author_id, to_tsvector('simple', body) FROM msh_keyed;
            INSERT INTO "{Side("msh_ft")}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM msh_ft;
            """);
    }
}
