using Dapper;
using Ferret.Abstractions;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

[SearchableEntity(Table = "rt_articles")]
[SearchGroup("content", FullTextConfig = "english")]
public sealed class RtArticle : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable] public string Sku { get; init; } = "";

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Title { get; init; } = "";
}

[SearchableEntity(Table = "rt_docs")]
public sealed class RtDoc : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.Vector, Group = "emb", EmbeddingDimensions = 8)]
    public string Body { get; init; } = "";
}

public sealed class RoundTripDbContext(DbContextOptions<RoundTripDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        // Ferret derives column names from its own snake_case convention, so map them explicitly.
        mb.Entity<RtArticle>(e =>
        {
            e.ToTable("rt_articles").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Sku).HasColumnName("sku");
            e.Property(x => x.Title).HasColumnName("title");
        });
        mb.Entity<RtDoc>(e =>
        {
            e.ToTable("rt_docs").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Body).HasColumnName("body");
        });
        mb.UseFerretSearchableAnnotations(typeof(RtArticle).Assembly);
    }
}

[Collection("pgvector")]
public class MigrationRoundTripTests(PgVectorFixture fx)
{
    private async Task<(NpgsqlConnection Conn, RoundTripDbContext Ctx)> ResetAsync()
    {
        var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync(@"
            DROP TABLE IF EXISTS rt_articles_search, rt_docs_vec, rt_articles, rt_docs CASCADE;
            DROP FUNCTION IF EXISTS rt_articles_search_sync() CASCADE;");
        var ctx = new RoundTripDbContext(new DbContextOptionsBuilder<RoundTripDbContext>()
            .UseNpgsql(fx.ConnectionString).EnableServiceProviderCaching(false).Options);
        return (conn, ctx);
    }

    [Fact]
    public async Task Up_creates_source_tables_and_side_tables_in_one_migration()
    {
        var (conn, ctx) = await ResetAsync();
        await using var _ = conn;
        await using var __ = ctx;
        var designModel = ctx.GetService<IDesignTimeModel>().Model;

        var ops = MigrationApply.Differ(ctx).GetDifferences(null, designModel.GetRelationalModel());
        await MigrationApply.ApplyAsync(ctx, ops, designModel);

        (await conn.QuerySingleAsync<int>(
            "SELECT count(*) FROM pg_constraint WHERE contype='f' AND conrelid IN ('rt_articles_search'::regclass,'rt_docs_vec'::regclass)"))
            .Should().Be(2);
        await conn.ExecuteAsync("INSERT INTO rt_articles (id, sku, title) VALUES (@Id, 'a', 'tractor')", new { Id = Guid.NewGuid() });
        (await conn.QuerySingleAsync<int>("SELECT count(*) FROM rt_articles_search")).Should().Be(1);
    }

    [Fact]
    public async Task Up_then_Down_leaves_no_ferret_objects()
    {
        var (conn, ctx) = await ResetAsync();
        await using var _ = conn;
        await using var __ = ctx;
        var designModel = ctx.GetService<IDesignTimeModel>().Model;
        var target = designModel.GetRelationalModel();
        var differ = MigrationApply.Differ(ctx);

        await MigrationApply.ApplyAsync(ctx, differ.GetDifferences(null, target), designModel);
        await MigrationApply.ApplyAsync(ctx, differ.GetDifferences(target, null), null);

        // Shared objects (pg_trgm, vector, ferret_reindex_jobs, ferret_vector_versions) are intentionally left in place.
        foreach (var sql in new[]
        {
            "SELECT count(*) FROM pg_class WHERE relname LIKE 'rt\\_%'",
            "SELECT count(*) FROM pg_proc WHERE proname LIKE 'rt\\_%'",
            "SELECT count(*) FROM pg_trigger WHERE tgname LIKE 'rt\\_%'",
        })
            (await conn.QuerySingleAsync<int>(sql)).Should().Be(0, sql);
    }
}
