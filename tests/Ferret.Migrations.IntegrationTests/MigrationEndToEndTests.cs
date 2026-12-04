using Dapper;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

[Collection("postgres")]
public class MigrationEndToEndTests
{
    private readonly PostgresFixture _fx;

    public MigrationEndToEndTests(PostgresFixture fx) => _fx = fx;

    [Fact]
    public async Task Diff_emits_pg_trgm_extension_and_gist_indexes_then_DDL_creates_them()
    {
        // 1. Reset schema — drop existing widgets_mig table + indexes from prior runs
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("DROP TABLE IF EXISTS widgets_mig CASCADE");
        await conn.ExecuteAsync("DROP INDEX IF EXISTS ix_widgets_mig_name_gist_trgm");
        await conn.ExecuteAsync("DROP INDEX IF EXISTS ix_widgets_mig_sku_gist_trgm");
        await conn.ExecuteAsync(@"CREATE TABLE widgets_mig (
            id uuid PRIMARY KEY,
            name text NOT NULL,
            sku text NOT NULL
        )");

        // 2. Build a DbContext + design-time service container
        var dbOpts = new DbContextOptionsBuilder<MigDbContext>()
            .UseNpgsql(_fx.ConnectionString)
            .EnableServiceProviderCaching(false)
            .Options;
        await using var ctx = new MigDbContext(dbOpts);

        var designModel = ctx.GetService<IDesignTimeModel>().Model;
        var ops = MigrationApply.Differ(ctx).GetDifferences(source: null, target: designModel.GetRelationalModel());

        var sql = ops.OfType<SqlOperation>().ToList();
        sql.Where(o => o.Sql.Contains("CREATE EXTENSION IF NOT EXISTS \"pg_trgm\"", StringComparison.Ordinal)).Should().HaveCount(1);
        sql.Where(o => o.Sql.Contains("gist_trgm_ops", StringComparison.Ordinal)).Should().HaveCount(2);

        // The source table already exists, so apply only Ferret's SQL (CONCURRENTLY indexes run outside a transaction).
        await MigrationApply.ApplyAsync(ctx, sql, designModel);

        // 5. Verify in Postgres
        var hasExtension = await conn.QuerySingleAsync<int>(
            "SELECT count(*) FROM pg_extension WHERE extname = 'pg_trgm'");
        hasExtension.Should().Be(1);

        var indexes = (await conn.QueryAsync<string>(@"
            SELECT indexname
            FROM pg_indexes
            WHERE tablename = 'widgets_mig'
              AND indexname LIKE 'ix_widgets_mig_%_gist_trgm'
            ORDER BY indexname")).ToList();

        indexes.Should().BeEquivalentTo(new[]
        {
            "ix_widgets_mig_name_gist_trgm",
            "ix_widgets_mig_sku_gist_trgm",
        });
    }
}
