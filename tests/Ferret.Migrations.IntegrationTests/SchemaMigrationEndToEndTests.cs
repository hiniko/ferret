using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Core.DependencyInjection;
using Ferret.Core.Engine;
using Ferret.Core.Engine.Reindex;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

// Both the attribute and ToTable name the schema: before the runtime registry reads EF's
// mapping, it learns the schema only from the attribute, while migrations use EF's.
[SearchableEntity(Schema = "traffic", Table = "mig_campaigns")]
[SearchGroup("content", FullTextConfig = "simple")]
public sealed class SchemaMigCampaign : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable] public string Name { get; init; } = "";

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Body { get; init; } = "";

    [SearchJoin(ForeignKey = "campaign_id")]
    public IReadOnlyList<SchemaMigTag> Tags { get; init; } = [];
}

// [SearchableEntity] only supplies the join hop's schema and table.
[SearchableEntity(Schema = "traffic", Table = "mig_tags")]
public sealed class SchemaMigTag
{
    public Guid Id { get; init; }
    public Guid CampaignId { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Label { get; init; } = "";
}

public sealed class SchemaMigDbContext(DbContextOptions<SchemaMigDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SchemaMigCampaign>(e =>
        {
            e.ToTable("mig_campaigns", "traffic");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasColumnName("id");
            e.Property(c => c.Name).HasColumnName("name");
            e.Property(c => c.Body).HasColumnName("body");
            e.Ignore(c => c.Tags);
        });
        modelBuilder.UseFerretSearchableAnnotations(this, typeof(SchemaMigCampaign).Assembly);
    }
}

[Collection("postgres")]
public class SchemaMigrationEndToEndTests(PostgresFixture fx)
{
    [Fact]
    public async Task Traffic_entity_and_custom_ferret_schema_round_trip()
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        // mig_tags is the joined table outside the EF model; it must exist before the change-tracking trigger.
        await conn.ExecuteAsync("""
            DROP SCHEMA IF EXISTS traffic CASCADE;
            DROP SCHEMA IF EXISTS ferret_meta CASCADE;
            CREATE SCHEMA traffic;
            CREATE TABLE traffic.mig_tags (id uuid PRIMARY KEY, campaign_id uuid NOT NULL, label text NOT NULL);
            """);

        var csb = new NpgsqlConnectionStringBuilder(fx.ConnectionString) { PersistSecurityInfo = true, SearchPath = "public" };
        var services = new ServiceCollection()
            .AddLogging()
            .AddFerret(o => o.ScanAssembly(typeof(SchemaMigCampaign).Assembly)
                .UseTrigramSearch()
                .UseFullTextSearch(f => f.DefaultReindex = ReindexMode.Concurrent)
                .UseHybridSearch(_ => { })
                .UseFerretSchema("ferret_meta"))
            .AddDbContext<SchemaMigDbContext>(o => o.UseNpgsql(csb.ConnectionString))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<SchemaMigDbContext>();
        var model = ctx.GetService<IDesignTimeModel>().Model;
        var differ = MigrationApply.Differ(ctx);

        var up = differ.GetDifferences(null, model.GetRelationalModel());

        up.Should().Contain(o => o is EnsureSchemaOperation && ((EnsureSchemaOperation)o).Name == "traffic");
        await MigrationApply.ApplyAsync(ctx, up, model);

        (await conn.ExecuteScalarAsync<bool>("""
            SELECT to_regclass('traffic.mig_campaigns_search') IS NOT NULL
               AND to_regclass('ferret_meta.ferret_reindex_jobs') IS NOT NULL
               AND to_regprocedure('traffic.mig_campaigns_search_sync()') IS NOT NULL
               AND to_regprocedure('traffic.mig_campaigns__traffic_mig_tags_ct()') IS NOT NULL
            """)).Should().BeTrue();
        (await conn.ExecuteScalarAsync<string>(
            "SELECT schemaname FROM pg_indexes WHERE indexname = 'ix_mig_campaigns_name_gist_trgm'")).Should().Be("traffic");
        (await conn.ExecuteScalarAsync<bool>("SELECT to_regclass('public.ferret_reindex_jobs') IS NULL")).Should().BeTrue();

        var id = Guid.NewGuid();
        await conn.ExecuteAsync(
            "INSERT INTO traffic.mig_campaigns (id, name, body) VALUES (@id, 'spring', 'meadow')", new { id });
        await conn.ExecuteAsync(
            "INSERT INTO traffic.mig_tags (id, campaign_id, label) VALUES (@tag, @id, 'giraffe')", new { tag = Guid.NewGuid(), id });

        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM ferret_meta.ferret_reindex_jobs WHERE entity = 'traffic.mig_campaigns' AND last_id = @id",
            new { id = id.ToString() })).Should().Be(1);
        (await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM ferret_meta.ferret_reindex_jobs WHERE entity <> 'traffic.mig_campaigns'")).Should().Be(0);

        var session = new DapperSession(
            _ => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            services.GetRequiredService<ISqlDialect>());
        await services.GetRequiredService<IReindexRunner>().DrainAsync(session, CancellationToken.None);

        var result = await services.GetRequiredService<IFerretEngine>().SearchOffsetAsync<SchemaMigCampaign, Guid>(
            session, new PagedQuery<SchemaMigCampaign, Guid> { Mode = PaginationMode.Offset, Search = "giraffe", Limit = 10 });
        result.Items.Select(c => c.Id).Should().Equal(id);

        var down = differ.GetDifferences(model.GetRelationalModel(), null);
        await MigrationApply.ApplyAsync(ctx, down, null);

        (await conn.ExecuteScalarAsync<bool>("""
            SELECT to_regclass('traffic.mig_campaigns_search') IS NULL
               AND to_regclass('traffic.mig_campaigns') IS NULL
               AND to_regclass('traffic.ix_mig_campaigns_name_gist_trgm') IS NULL
               AND to_regprocedure('traffic.mig_campaigns_search_sync()') IS NULL
               AND to_regprocedure('traffic.mig_campaigns__traffic_mig_tags_ct()') IS NULL
               AND NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'traffic.mig_tags'::regclass AND NOT tgisinternal)
            """)).Should().BeTrue();
    }
}
