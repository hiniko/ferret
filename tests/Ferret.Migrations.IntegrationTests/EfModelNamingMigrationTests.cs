using Dapper;
using Ferret.Abstractions.Querying;
using Ferret.Core.DependencyInjection;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.EntityFrameworkCore.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Migrations.IntegrationTests;

// No Table/Schema/SearchColumn on purpose: every name comes from EF, whose default columns are "Id" and "Body".
[SearchableEntity]
[SearchGroup("content", FullTextConfig = "simple")]
public sealed class EfIdDoc
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Body { get; init; } = "";
}

public sealed class EfIdDbContext(DbContextOptions<EfIdDbContext> options) : DbContext(options)
{
    public DbSet<EfIdDoc> Docs => Set<EfIdDoc>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EfIdDoc>().ToTable("EfIdDocs");
        modelBuilder.UseFerretSearchableAnnotations(this, typeof(EfIdDoc).Assembly);
    }
}

[Collection("postgres")]
public class EfModelNamingMigrationTests(PostgresFixture fx)
{
    [Fact]
    public async Task Ef_default_Id_column_migrates_and_queries()
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            DROP TABLE IF EXISTS "EfIdDocs_search", "EfIdDocs" CASCADE;
            DROP FUNCTION IF EXISTS public."EfIdDocs_search_sync"() CASCADE;
            """);

        var csb = new NpgsqlConnectionStringBuilder(fx.ConnectionString) { PersistSecurityInfo = true };
        var services = new ServiceCollection()
            .AddLogging()
            .AddFerret(o => o.ScanAssembly(typeof(EfIdDoc).Assembly).UseFullTextSearch())
            .AddDbContext<EfIdDbContext>(o => o.UseNpgsql(csb.ConnectionString))
            .AddFerretEntityFrameworkCore<EfIdDbContext>(o => o.UseEfModelNaming())
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<EfIdDbContext>();
        var model = ctx.GetService<IDesignTimeModel>().Model;

        var up = MigrationApply.Differ(ctx).GetDifferences(null, model.GetRelationalModel());
        await MigrationApply.ApplyAsync(ctx, up, model);

        var id = Guid.NewGuid();
        ctx.Docs.Add(new EfIdDoc { Id = id, Body = "meadow giraffe" });
        await ctx.SaveChangesAsync();

        var sideKey = (await conn.QueryAsync<string>("""
            SELECT column_name FROM information_schema.key_column_usage
            WHERE table_schema = 'public' AND table_name = 'EfIdDocs_search' AND constraint_name IN
              (SELECT constraint_name FROM information_schema.table_constraints
               WHERE table_schema = 'public' AND constraint_type = 'PRIMARY KEY')
            """)).ToList();
        sideKey.Should().Equal("Id");

        var fkTarget = await conn.ExecuteScalarAsync<string>("""
            SELECT ccu.column_name FROM information_schema.table_constraints tc
            JOIN information_schema.constraint_column_usage ccu USING (constraint_name, constraint_schema)
            WHERE tc.table_schema = 'public' AND tc.table_name = 'EfIdDocs_search' AND tc.constraint_type = 'FOREIGN KEY'
            """);
        fkTarget.Should().Be("Id");

        var query = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();
        var result = await query.SearchOffsetAsync<EfIdDoc, Guid>(
            new PagedQuery<EfIdDoc, Guid> { Mode = PaginationMode.Offset, Search = "giraffe", Limit = 10 });
        result.Items.Select(d => d.Id).Should().Equal(id);

        await MigrationApply.ApplyAsync(ctx, MigrationApply.Differ(ctx).GetDifferences(model.GetRelationalModel(), null), null);
    }
}
