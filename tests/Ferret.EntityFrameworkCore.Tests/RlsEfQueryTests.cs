using Ferret.Abstractions.Querying;
using Ferret.Core.Backends.FullText;
using Ferret.Core.DependencyInjection;
using Ferret.Core.IntegrationTests.Tenancy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.EntityFrameworkCore.Tests;

/// <summary>
/// WP3, EF path: Ferret's SQL runs on the DbContext's connection, so a tenant set on that
/// connection (<c>set_config</c>) bounds full-text totals and pages through the source scope.
/// </summary>
[Collection("postgres")]
public sealed class RlsEfQueryTests
{
    private readonly PostgresFixture _fixture;

    public RlsEfQueryTests(PostgresFixture fixture) => _fixture = fixture;

    [SearchableEntity(Table = "rls_docs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class RlsDoc
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    private sealed class RlsContext(DbContextOptions<RlsContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<RlsDoc>(b =>
            {
                b.ToTable("rls_docs");
                b.HasKey(e => e.Id);
                b.Property(e => e.Id).HasColumnName("id");
                b.Property(e => e.TenantId).HasColumnName("tenant_id");
                b.Property(e => e.Body).HasColumnName("body");
            });
    }

    [Fact]
    public async Task Ef_query_service_runs_on_the_tenant_connection()
    {
        var connStr = _fixture.UniqueConnectionString();
        await using (var ctx = new RlsContext(new DbContextOptionsBuilder<RlsContext>().UseNpgsql(connStr).Options))
            await ctx.Database.EnsureCreatedAsync();
        await SeedAsync(connStr);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RlsContext>(o => o.UseNpgsql(connStr));
        services.AddFerret(o => o
            .ScanAssembly(typeof(RlsDoc).Assembly)
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple"));
        services.AddFerretEntityFrameworkCore<RlsContext>();
        await using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<RlsContext>();
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlAsync(
            $"SET ROLE ferret_app; SELECT set_config('app.tenant_id', {RlsHarness.TenantA.ToString()}, false)");

        var result = await scope.ServiceProvider.GetRequiredService<IFerretQueryService>()
            .SearchOffsetAsync(new PagedQuery<RlsDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 10, RequestTotalCount = true });

        result.TotalCount.Should().Be(3);
        result.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
    }

    private static async Task SeedAsync(string connStr)
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var sidecar = FullTextSidecarNaming.TableName("rls_docs", ft);
        var col = FullTextSidecarNaming.ColumnName("content", ft);

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        var values = string.Join(", ",
            Enumerable.Range(1, 3).Select(i => $"(gen_random_uuid(), '{RlsHarness.TenantA}', 'alpha report {i}')")
                .Concat(Enumerable.Range(1, 5).Select(i => $"(gen_random_uuid(), '{RlsHarness.TenantB}', 'beta report {i}')")));
        await using (var cmd = new NpgsqlCommand($"""
            {FullTextDdlBuilder.CreateSidecarTable(sidecar, null, "rls_docs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(sidecar, null, col)}
            INSERT INTO rls_docs (id, tenant_id, body) VALUES {values};
            INSERT INTO "{sidecar}" (id, "{col}") SELECT id, to_tsvector('simple', body) FROM rls_docs;
            """, conn))
            await cmd.ExecuteNonQueryAsync();

        await RlsHarness.EnableAsync(conn, "rls_docs");
        await RlsHarness.GrantAsync(conn, "public");
    }
}
