using System.Collections;
using System.Data;
using System.Data.Common;
using Dapper;
using Ferret.Abstractions;
using Ferret.Abstractions.Querying;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Core.IntegrationTests.Tenancy;
using Ferret.EntityFrameworkCore;
using Ferret.EntityFrameworkCore.DependencyInjection;
using Microsoft.EntityFrameworkCore.Storage;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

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

    public sealed class TxContext(DbContextOptions<TxContext> options) : DbContext(options)
    {
        public DbSet<TxDoc> Docs => Set<TxDoc>();

        protected override void OnModelCreating(ModelBuilder b) =>
            b.Entity<TxDoc>(e => { e.ToTable("tx_docs"); e.HasKey(d => d.Id); e.Property(d => d.TenantId).HasColumnName("tenant_id"); e.Property(d => d.Body).HasColumnName("body"); e.Property(d => d.Id).HasColumnName("id"); });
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

        session.Executions.Should().HaveCountGreaterThanOrEqualTo(5);
        session.Executions.Should().OnlyContain(t => ReferenceEquals(t, tx.GetDbTransaction()));
    }

    private static PagedQuery<TxDoc, Guid> Query(string? term) =>
        new() { Mode = PaginationMode.Offset, Search = term, Limit = 10 };

    private ServiceProvider Services()
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(o => o.ScanAssembly(typeof(TxDoc).Assembly)
            .UseFullTextSearch(ft => ft.DefaultConfig = "simple"));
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
        await RlsHarness.GrantAsync(conn, "public");
    }

    // ---- recording decorators: capture DbCommand/DbBatch.Transaction at execution time ----

    private sealed class RecordingSession(IFerretSession inner) : IFerretSession
    {
        public List<DbTransaction?> Executions { get; } = [];
        public ISqlDialect Dialect => inner.Dialect;
        public IEntityHydrator Hydrator => inner.Hydrator;
        public DbTransaction? CurrentTransaction => inner.CurrentTransaction;
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct) =>
            new RecordingConnection(await inner.OpenConnectionAsync(ct), Executions);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RecordingConnection(DbConnection inner, List<DbTransaction?> log) : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value!; }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);
        protected override DbCommand CreateDbCommand() => new RecordingCommand(inner.CreateCommand(), this, log);
        public override bool CanCreateBatch => inner.CanCreateBatch;
        protected override DbBatch CreateDbBatch() => new RecordingBatch(inner.CreateBatch(), this, log);
    }

    private sealed class RecordingCommand(DbCommand inner, DbConnection connection, List<DbTransaction?> log) : DbCommand
    {
        #pragma warning disable CS8765
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
#pragma warning restore CS8765
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        protected override DbConnection? DbConnection { get => connection; set { } }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        public override int ExecuteNonQuery() { log.Add(inner.Transaction); return inner.ExecuteNonQuery(); }
        public override object? ExecuteScalar() { log.Add(inner.Transaction); return inner.ExecuteScalar(); }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) { log.Add(inner.Transaction); return inner.ExecuteReader(behavior); }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class RecordingBatch(DbBatch inner, DbConnection connection, List<DbTransaction?> log) : DbBatch
    {
        protected override DbBatchCommandCollection DbBatchCommands => inner.BatchCommands;
        protected override DbConnection? DbConnection { get => connection; set { } }
        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
        public override int Timeout { get => inner.Timeout; set => inner.Timeout = value; }
        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbBatchCommand CreateDbBatchCommand() => inner.CreateBatchCommand();
        public override int ExecuteNonQuery() { log.Add(inner.Transaction); return inner.ExecuteNonQuery(); }
        public override object? ExecuteScalar() { log.Add(inner.Transaction); return inner.ExecuteScalar(); }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) { log.Add(inner.Transaction); return inner.ExecuteReader(behavior); }
        public override Task<int> ExecuteNonQueryAsync(CancellationToken ct = default) { log.Add(inner.Transaction); return inner.ExecuteNonQueryAsync(ct); }
        public override Task<object?> ExecuteScalarAsync(CancellationToken ct = default) { log.Add(inner.Transaction); return inner.ExecuteScalarAsync(ct); }
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct) { log.Add(inner.Transaction); return inner.ExecuteReaderAsync(behavior, ct); }
        public override Task PrepareAsync(CancellationToken ct = default) => inner.PrepareAsync(ct);
        public override void Dispose() => inner.Dispose();
    }
}
