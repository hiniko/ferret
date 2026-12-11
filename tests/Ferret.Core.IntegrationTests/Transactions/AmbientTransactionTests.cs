using System.Collections;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Transactions;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Querying;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Embeddings;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Core.IntegrationTests.Tenancy;
using Ferret.EntityFrameworkCore;
using Ferret.EntityFrameworkCore.DependencyInjection;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using RecordingSession = Ferret.Core.IntegrationTests.Transactions.Recording.RecordingSession;

namespace Ferret.Core.IntegrationTests.Transactions;

/// <summary>
/// WP7: Ferret commands run inside the caller's open transaction, so they see its
/// <c>SET LOCAL</c> tenant setting. Tenant A has 3 rows matching "report", tenant B has 5.
/// </summary>
[Collection("pgvector")]
public class AmbientTransactionTests
{
    private readonly PgVectorFixture _fx;

    public AmbientTransactionTests(PgVectorFixture fx) => _fx = fx;

    [SearchableEntity(Table = "tx_docs")]
    [SearchGroup("content", FullTextConfig = "simple")]
    public sealed class TxDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")] public string Body { get; init; } = "";
    }

    [SearchableEntity(Table = "tx_vdocs")]
    public sealed class TxVDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public Guid TenantId { get; init; }
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
    }

    // Hybrid: trigram (Title) + vector (Body).
    [SearchableEntity(Table = "tx_hvdocs")]
    public sealed class TxHybridDoc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable] public Guid TenantId { get; init; }
        [Searchable] public string Title { get; init; } = "";
        [Searchable(Backend = SearchBackend.Vector, Group = "content", EmbeddingDimensions = 8)] public string Body { get; init; } = "";
    }

    public sealed class TxContext(DbContextOptions<TxContext> options) : DbContext(options)
    {
        public DbSet<TxDoc> Docs => Set<TxDoc>();

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<TxVDoc>(e => { e.ToTable("tx_vdocs"); e.HasKey(d => d.Id); e.Property(d => d.TenantId).HasColumnName("tenant_id"); e.Property(d => d.Body).HasColumnName("body"); e.Property(d => d.Id).HasColumnName("id"); });
            b.Entity<TxHybridDoc>(e => { e.ToTable("tx_hvdocs"); e.HasKey(d => d.Id); e.Property(d => d.TenantId).HasColumnName("tenant_id"); e.Property(d => d.Title).HasColumnName("title"); e.Property(d => d.Body).HasColumnName("body"); e.Property(d => d.Id).HasColumnName("id"); });
            b.Entity<TxDoc>(e => { e.ToTable("tx_docs"); e.HasKey(d => d.Id); e.Property(d => d.TenantId).HasColumnName("tenant_id"); e.Property(d => d.Body).HasColumnName("body"); e.Property(d => d.Id).HasColumnName("id"); });
        }
    }

    private static string SetTenant(Guid tenant) =>
        $"SET LOCAL ROLE {RlsHarness.AppRole}; SELECT set_config('app.tenant_id', '{tenant}', true)";

    [Fact]
    public async Task FullText_inside_ef_transaction_sees_set_local_tenant()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));

        var r = await service.SearchOffsetAsync<TxDoc, Guid>(Query("report"));

        r.TotalCount.Should().Be(3);
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        (await ctx.Database.SqlQueryRaw<string>("SELECT current_setting('app.tenant_id', true) AS \"Value\"").SingleAsync())
            .Should().Be(RlsHarness.TenantA.ToString());
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Session_reports_ef_current_transaction()
    {
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var session = new EntityFrameworkSession(ctx, scope.ServiceProvider.GetRequiredService<ISqlDialect>());

        session.CurrentTransaction.Should().BeNull();
        await using var tx = await ctx.Database.BeginTransactionAsync();
        session.CurrentTransaction.Should().BeSameAs(tx.GetDbTransaction());
    }

    [Fact]
    public async Task Dapper_session_over_caller_transaction()
    {
        await SeedAsync();
        await using var sp = Services();
        var engine = sp.GetRequiredService<IFerretEngine>();
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(SetTenant(RlsHarness.TenantA), transaction: tx);

        var session = new DapperSession(tx, sp.GetRequiredService<ISqlDialect>());
        var r = await engine.SearchOffsetAsync<TxDoc, Guid>(session, Query("report"));
        session.CurrentTransaction.Should().BeSameAs(tx);
        await session.DisposeAsync();

        r.TotalCount.Should().Be(3);
        r.Items.Should().OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        conn.State.Should().Be(ConnectionState.Open);
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Multi_search_inside_ef_transaction_sees_set_local_tenant()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));

        var r = await service.MultiSearchAsync(q => q.Search("report").Entity<TxDoc>(d => new TxDoc { TenantId = d.TenantId }));

        r.HitsOf<TxDoc>().Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
    }

    // Npgsql runs a command in the connection's transaction even when DbCommand.Transaction is
    // null, so the tests above cannot tell enlistment from its absence. This one reads the
    // property on every command and batch the engine executes.
    [Fact]
    public async Task Every_engine_command_is_enlisted_in_the_session_transaction()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IFerretEngine>();
        var inner = new EntityFrameworkSession(ctx, scope.ServiceProvider.GetRequiredService<ISqlDialect>());
        var session = new RecordingSession(inner);

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));

        await engine.SearchOffsetAsync<TxDoc, Guid>(session, Query("report"));
        await engine.SearchOffsetAsync<TxDoc, Guid>(session, Query(null));
        await engine.SearchCursorAsync<TxDoc, Guid>(session, Query(null) with { Mode = PaginationMode.Cursor });
        await engine.SearchCursorAsync<TxDoc, Guid>(session, Query("report") with { Mode = PaginationMode.Cursor });
        await engine.MultiSearchAsync(session, q => q.Search("report").Entity<TxDoc>(d => new TxDoc { TenantId = d.TenantId }));

        session.Executions.Should().HaveCount(5);
        session.Executions.Should().OnlyContain(t => ReferenceEquals(t, tx.GetDbTransaction()));
    }

    [Fact]
    public async Task Dapper_hydration_is_enlisted_in_the_caller_transaction()
    {
        await SeedAsync();
        await using var sp = Services();
        var engine = sp.GetRequiredService<IFerretEngine>();
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync(SetTenant(RlsHarness.TenantA), transaction: tx);
        var session = new RecordingSession(new DapperSession(tx, sp.GetRequiredService<ISqlDialect>()));

        var r = await engine.SearchOffsetAsync<TxDoc, Guid>(session, Query("report"));

        r.Items.Should().HaveCount(3);
        session.Executions.Should().HaveCount(2); // ranking query + Dapper hydration
        session.Executions.Should().OnlyContain(t => ReferenceEquals(t, tx));
    }

    private const string EfSearchSql = "SELECT current_setting('hnsw.ef_search') AS \"Value\"";

    [Fact]
    public async Task Vector_inside_ef_transaction_sees_set_local_tenant_and_does_not_throw()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));

        var r = await service.SearchOffsetAsync<TxVDoc, Guid>(new PagedQuery<TxVDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 3 });

        r.TotalCount.Should().BeNull();
        r.HasMore.Should().BeFalse("Limit 3 over the tenant's 3 rows; a scoping leak would see 8");
        r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Vector_settings_do_not_leak_into_caller_transaction()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();

        await using var tx = await ctx.Database.BeginTransactionAsync();
        await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));
        await ctx.Database.ExecuteSqlRawAsync("SET LOCAL hnsw.ef_search = 17");

        var v = await service.SearchOffsetAsync<TxVDoc, Guid>(new PagedQuery<TxVDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 3 });
        (await ctx.Database.SqlQueryRaw<string>(EfSearchSql).SingleAsync()).Should().Be("17");

        var h = await service.SearchOffsetAsync<TxHybridDoc, Guid>(new PagedQuery<TxHybridDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 3 });
        (await ctx.Database.SqlQueryRaw<string>(EfSearchSql).SingleAsync()).Should().Be("17");

        v.HasMore.Should().BeFalse("Limit 3 over the tenant's 3 rows; a scoping leak would see 8");
        v.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        h.HasMore.Should().BeFalse("Limit 3 over the tenant's 3 rows; a scoping leak would see 8");
        h.TotalCount.Should().BeNull("hybrid never counts");
        h.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Vector_inside_transaction_scope()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();

        using (var ts = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await ctx.Database.OpenConnectionAsync(); // opens inside the scope, so it enlists
            await ctx.Database.ExecuteSqlRawAsync(SetTenant(RlsHarness.TenantA));

            var r = await service.SearchOffsetAsync<TxVDoc, Guid>(new PagedQuery<TxVDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 3 });

            r.TotalCount.Should().BeNull();
            r.HasMore.Should().BeFalse("Limit 3 over the tenant's 3 rows; a scoping leak would see 8");
            r.Items.Should().HaveCount(3).And.OnlyContain(d => d.TenantId == RlsHarness.TenantA);
            ts.Complete();
        }
    }

    // A scope the connection did not join (opened before it) has no transaction block, so
    // SAVEPOINT would fail; the engine must fall back to its own transaction.
    [Fact]
    public async Task Vector_in_scope_with_connection_opened_before_it_uses_own_transaction()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var service = scope.ServiceProvider.GetRequiredService<IFerretQueryService>();
        await ctx.Database.OpenConnectionAsync();

        using var ts = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var r = await service.SearchOffsetAsync<TxVDoc, Guid>(new PagedQuery<TxVDoc, Guid> { Mode = PaginationMode.Offset, Search = "report", Limit = 10 });

        r.TotalCount.Should().BeNull();
        r.Items.Should().HaveCount(8); // owner connection, no tenant role
        ts.Complete();
    }

    [Fact]
    public async Task Reindex_inside_transaction_throws()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IFerretEngine>();
        var session = new EntityFrameworkSession(ctx, scope.ServiceProvider.GetRequiredService<ISqlDialect>());

        await using var tx = await ctx.Database.BeginTransactionAsync();
        var act = () => engine.ReindexAsync<TxDoc>(session, "content");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("outside the transaction");
    }

    [Fact]
    public async Task Reindex_inside_transaction_scope_throws()
    {
        await SeedAsync();
        await using var sp = Services();
        await using var scope = sp.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<TxContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IFerretEngine>();
        var session = new EntityFrameworkSession(ctx, scope.ServiceProvider.GetRequiredService<ISqlDialect>());

        using var ts = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await ctx.Database.OpenConnectionAsync(); // enlists
        var act = () => engine.ReindexAsync<TxDoc>(session, "content");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("outside the transaction");
    }

    private static PagedQuery<TxDoc, Guid> Query(string? term) =>
        new() { Mode = PaginationMode.Offset, Search = term, Limit = 10, RequestTotalCount = true };

    private ServiceProvider Services()
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(TxDoc).Assembly)
            .UseTrigramSearch()
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple")
            .UseVectorSearch(v =>
            {
                v.EfSearch = 40;
                v.UseEmbeddingProvider(_ => new FakeEmbeddingProvider(8));
            })
            .UseHybridSearch(_ => { }));
        sc.AddDbContext<TxContext>(o => o.UseNpgsql(_fx.ConnectionString));
        sc.AddFerretEntityFrameworkCore<TxContext>();
        return sc.BuildServiceProvider();
    }

    private async Task SeedAsync()
    {
        var ft = new FullTextOptions { DefaultConfig = "simple" };
        var ftCol = FullTextSidecarNaming.ColumnName("content", ft);
        var side = FullTextSidecarNaming.TableName("tx_docs", ft);

        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS tx_docs CASCADE;
            DROP TABLE IF EXISTS "{side}" CASCADE;
            CREATE TABLE tx_docs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            {FullTextDdlBuilder.CreateSidecarTable(side, null, "tx_docs", null, "id", "uuid")}
            {FullTextDdlBuilder.AddGroupColumn(side, null, ftCol)}
            """);
        for (var i = 1; i <= 3; i++)
            await conn.ExecuteAsync("INSERT INTO tx_docs VALUES (@id, @t, @b)", new { id = Guid.NewGuid(), t = RlsHarness.TenantA, b = $"alpha report {i}" });
        for (var i = 1; i <= 5; i++)
            await conn.ExecuteAsync("INSERT INTO tx_docs VALUES (@id, @t, @b)", new { id = Guid.NewGuid(), t = RlsHarness.TenantB, b = $"beta report report {i}" });
        await conn.ExecuteAsync($"""INSERT INTO "{side}" (id, "{ftCol}") SELECT id, to_tsvector('simple', body) FROM tx_docs;""");
        await RlsHarness.EnableAsync(conn, "tx_docs");
        await SeedVectorAsync(conn);
        await RlsHarness.GrantAsync(conn, "public");
    }

    private static async Task SeedVectorAsync(NpgsqlConnection conn)
    {
        var vo = new VectorOptions();
        var provider = new FakeEmbeddingProvider(8);
        var vcol = VectorSidecarNaming.ColumnName("content", vo, VectorSidecarNaming.CurrentVersion);
        string Vec(string table) => VectorSidecarNaming.TableName(table, vo);

        await conn.ExecuteAsync($"""
            DROP TABLE IF EXISTS tx_vdocs, tx_hvdocs CASCADE;
            DROP TABLE IF EXISTS "{Vec("tx_vdocs")}", "{Vec("tx_hvdocs")}" CASCADE;
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE TABLE tx_vdocs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, body text NOT NULL);
            CREATE TABLE tx_hvdocs (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, title text NOT NULL, body text NOT NULL);
            {VectorDdlBuilder.CreateVersionRegistry("public")}
            {VectorDdlBuilder.CreateSidecarTable(Vec("tx_vdocs"), null, "tx_vdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(Vec("tx_vdocs"), null, vcol, provider.Dimensions)}
            {VectorDdlBuilder.CreateSidecarTable(Vec("tx_hvdocs"), null, "tx_hvdocs", null, "id", "uuid")}
            {VectorDdlBuilder.AddGroupColumn(Vec("tx_hvdocs"), null, vcol, provider.Dimensions)}
            DELETE FROM ferret_vector_versions WHERE entity IN ('public.tx_vdocs', 'public.tx_hvdocs');
            INSERT INTO ferret_vector_versions (entity, group_name, model, dimensions, column_name, status) VALUES
                ('public.tx_vdocs', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active'),
                ('public.tx_hvdocs', 'content', '{provider.ModelId}', {provider.Dimensions}, '{vcol}', 'active');
            """);

        var rows = new List<(Guid Id, Guid Tenant, string Body)>();
        for (var i = 1; i <= 3; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantA, $"alpha report {i}"));
        for (var i = 1; i <= 5; i++) rows.Add((Guid.NewGuid(), RlsHarness.TenantB, $"beta report report {i}"));
        foreach (var (id, tenant, body) in rows)
        {
            await conn.ExecuteAsync("INSERT INTO tx_vdocs VALUES (@id, @tenant, @body)", new { id, tenant, body });
            await conn.ExecuteAsync("INSERT INTO tx_hvdocs VALUES (@id, @tenant, @body, @body)", new { id, tenant, body });
            var vec = await provider.EmbedAsync(body, default);
            var lit = "[" + string.Join(",", vec.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";
            foreach (var table in new[] { "tx_vdocs", "tx_hvdocs" })
                await conn.ExecuteAsync($"INSERT INTO \"{Vec(table)}\" (id, \"{vcol}\") VALUES (@id, @vec::vector)", new { id, vec = lit });
        }

        await RlsHarness.EnableAsync(conn, "tx_vdocs");
        await RlsHarness.EnableAsync(conn, "tx_hvdocs");
    }
}
