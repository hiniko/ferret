using Dapper;
using Ferret.Abstractions;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

[SearchableEntity(Table = "vec_products")]
public sealed class VecProduct : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)]
    public string Description { get; init; } = "";
}

public sealed class VectorMigDbContext : DbContext
{
    public VectorMigDbContext(DbContextOptions<VectorMigDbContext> opts) : base(opts) { }

    public DbSet<VecProduct> Products => Set<VecProduct>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<VecProduct>(e =>
        {
            e.ToTable("vec_products");
            e.HasKey(p => p.Id);
            e.Property(p => p.Description).IsRequired();
        });
        modelBuilder.UseFerretSearchableAnnotations(typeof(VecProduct).Assembly);
    }
}

[Collection("pgvector")]
public class VectorMigrationEndToEndTests
{
    private readonly PgVectorFixture _fx;

    public VectorMigrationEndToEndTests(PgVectorFixture fx) => _fx = fx;

    [Fact]
    public async Task Diff_emits_vector_ddl_then_apply_creates_extension_column_and_hnsw_index()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();

        await conn.ExecuteAsync(@"
            DROP TABLE IF EXISTS vec_products_vec CASCADE;
            DROP TABLE IF EXISTS vec_products CASCADE;
            CREATE TABLE vec_products (id uuid PRIMARY KEY, description text NOT NULL);");

        var dbOpts = new DbContextOptionsBuilder<VectorMigDbContext>()
            .UseNpgsql(_fx.ConnectionString)
            .EnableServiceProviderCaching(false)
            .Options;
        await using var ctx = new VectorMigDbContext(dbOpts);

        var designModel = ctx.GetService<IDesignTimeModel>().Model;
        var ops = MigrationApply.Differ(ctx)
            .GetDifferences(source: null, target: designModel.GetRelationalModel())
            .OfType<SqlOperation>().ToList();

        ops.Should().ContainSingle(o => o.Sql.Contains("CREATE EXTENSION IF NOT EXISTS \"vector\"", StringComparison.Ordinal));
        ops.Should().ContainSingle(o => o.Sql.Contains("CREATE TABLE IF NOT EXISTS \"vec_products_vec\"", StringComparison.Ordinal));
        ops.Should().Contain(o => o.Sql.Contains("ferret_vector_versions", StringComparison.Ordinal));

        await MigrationApply.ApplyAsync(ctx, ops, designModel);

        (await conn.QuerySingleAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname='vector')"))
            .Should().BeTrue();
        (await conn.QuerySingleAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='vec_products_vec' AND column_name='content_embedding_v1' AND udt_name='vector')"))
            .Should().BeTrue();
        (await conn.QuerySingleAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE indexname='ix_vec_products_vec_content_embedding_v1_hnsw')"))
            .Should().BeTrue();
        (await conn.QuerySingleAsync<bool>(
            "SELECT to_regclass('public.ferret_vector_versions') IS NOT NULL"))
            .Should().BeTrue();
    }
}
