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

// Three revisions of the same table: v1 has one group, v2 alters it, v3 adds a second group.
[SearchableEntity(Table = "ft_reemit")]
[SearchGroup("content", FullTextConfig = "english")]
public sealed class ReemitV1 : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Notes { get; init; } = "";
}

[SearchableEntity(Table = "ft_reemit")]
[SearchGroup("content", FullTextConfig = "english")]
public sealed class ReemitV2 : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Description { get; init; } = "";
    public string Notes { get; init; } = "";
}

[SearchableEntity(Table = "ft_reemit")]
[SearchGroup("content", FullTextConfig = "english")]
[SearchGroup("extra", FullTextConfig = "english")]
public sealed class ReemitV3 : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Name { get; init; } = "";
    [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Description { get; init; } = "";
    [Searchable(Backend = SearchBackend.FullText, Group = "extra")] public string Notes { get; init; } = "";
}

public abstract class ReemitDbContext<T>(DbContextOptions options) : DbContext(options) where T : class
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<T>(e =>
        {
            e.ToTable("ft_reemit").HasKey("Id");
            e.Property("Id").HasColumnName("id");
            e.Property("Name").HasColumnName("name");
            e.Property("Description").HasColumnName("description");
            e.Property("Notes").HasColumnName("notes");
        });
        mb.UseFerretSearchableAnnotations(typeof(T).Assembly);
    }
}

public sealed class ReemitV1Context(DbContextOptions<ReemitV1Context> o) : ReemitDbContext<ReemitV1>(o);
public sealed class ReemitV2Context(DbContextOptions<ReemitV2Context> o) : ReemitDbContext<ReemitV2>(o);
public sealed class ReemitV3Context(DbContextOptions<ReemitV3Context> o) : ReemitDbContext<ReemitV3>(o);

[Collection("postgres")]
public class SyncTriggerReemissionTests(PostgresFixture fx)
{
    [Fact]
    public async Task Altering_a_group_and_adding_a_second_group_reapply_the_sync_trigger()
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            DROP TABLE IF EXISTS ft_reemit_search, ft_reemit CASCADE;
            DROP FUNCTION IF EXISTS ft_reemit_search_sync() CASCADE;
            """);

        DbContextOptions<TC> Opts<TC>() where TC : DbContext =>
            new DbContextOptionsBuilder<TC>().UseNpgsql(fx.ConnectionString).EnableServiceProviderCaching(false).Options;
        await using var c1 = new ReemitV1Context(Opts<ReemitV1Context>());
        await using var c2 = new ReemitV2Context(Opts<ReemitV2Context>());
        await using var c3 = new ReemitV3Context(Opts<ReemitV3Context>());
        var m1 = c1.GetService<IDesignTimeModel>().Model;
        var m2 = c2.GetService<IDesignTimeModel>().Model;
        var m3 = c3.GetService<IDesignTimeModel>().Model;
        var differ = MigrationApply.Differ(c1);

        await MigrationApply.ApplyAsync(c1, differ.GetDifferences(null, m1.GetRelationalModel()), m1);
        // (a) alter the existing group
        await MigrationApply.ApplyAsync(c2, differ.GetDifferences(m1.GetRelationalModel(), m2.GetRelationalModel()), m2);
        // (b) add a second group
        await MigrationApply.ApplyAsync(c3, differ.GetDifferences(m2.GetRelationalModel(), m3.GetRelationalModel()), m3);

        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM pg_trigger WHERE tgname = 'ft_reemit_search_sync_t' AND NOT tgisinternal")).Should().Be(1);
        await conn.ExecuteAsync("INSERT INTO ft_reemit VALUES (@id, 'tractor', 'diesel', 'mud')", new { id = Guid.NewGuid() });
        (await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM ft_reemit_search WHERE extra_tsv @@ websearch_to_tsquery('english','mud') AND content_tsv @@ websearch_to_tsquery('english','diesel'))"))
            .Should().BeTrue();
    }
}
