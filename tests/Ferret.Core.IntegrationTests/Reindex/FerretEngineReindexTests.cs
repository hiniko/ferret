using System.Data.Common;
using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Hydration.Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Reindex;

[Collection("postgres")]
public class FerretEngineReindexTests
{
    private readonly PostgresFixture _fx;

    public FerretEngineReindexTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = ReindexTestSchema.SourceTable)]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class ReindexDoc : ISearchableEntity<long>
    {
        public long Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 2.0f)]
        public string Title { get; init; } = "";

        [Searchable(Backend = SearchBackend.FullText, Group = "content", Weight = 1.0f)]
        public string Body { get; init; } = "";
    }

    [Fact]
    public async Task ReindexAsync_populates_sidecar()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 250);

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(opts => opts
            .ScanAssembly(typeof(ReindexDoc).Assembly)
            .UseFullTextSearch(ft => ft.DefaultConfig = "english"));
        await using var sp = sc.BuildServiceProvider();

        var engine = sp.GetRequiredService<IFerretEngine>();
        var dialect = sp.GetRequiredService<ISqlDialect>();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialect);

        await engine.ReindexAsync<ReindexDoc>(
            session,
            "content",
            new ReindexOptions { BatchSize = 100 },
            CancellationToken.None);

        await using var check = conn.CreateCommand();
        check.CommandText = $"""
            SELECT count(*),
                   count(*) FILTER (WHERE content_tsv IS NULL)
            FROM {ReindexTestSchema.SidecarTable};
            """;
        await using var reader = await check.ExecuteReaderAsync();
        await reader.ReadAsync();
        reader.GetInt64(0).Should().Be(250);
        reader.GetInt64(1).Should().Be(0);
    }

    [Fact]
    public async Task ReindexAsync_throws_when_group_absent()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 1);

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(opts => opts
            .ScanAssembly(typeof(ReindexDoc).Assembly)
            .UseFullTextSearch(ft => ft.DefaultConfig = "english"));
        await using var sp = sc.BuildServiceProvider();

        var engine = sp.GetRequiredService<IFerretEngine>();
        var dialect = sp.GetRequiredService<ISqlDialect>();

        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            dialect);

        var act = () => engine.ReindexAsync<ReindexDoc>(
            session,
            "does_not_exist",
            new ReindexOptions { BatchSize = 100 },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ReindexAsync_without_a_jobs_table_waits_for_an_owner_edit_and_indexes_its_text()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 3);
        await using (var ddl = conn.CreateCommand())
        {
            // An Inline-only setup: the owner sync trigger, and no ferret_reindex_jobs.
            ddl.CommandText =
                FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
                    ReindexTestSchema.SidecarTable, null, ReindexTestSchema.SourceTable, null,
                    ReindexTestSchema.IdColumn, "reindex_docs_nojobs_sync", "reindex_docs_nojobs_sync",
                    ReindexTestSchema.ColumnSuffix, ReindexTestSchema.Groups()) +
                "DROP SCHEMA IF EXISTS ferret_nojobs CASCADE;";
            await ddl.ExecuteNonQueryAsync();
        }

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddFerret(opts => opts
            .ScanAssembly(typeof(ReindexDoc).Assembly)
            .UseFerretSchema("ferret_nojobs")
            .UseFullTextSearch(ft => ft.DefaultConfig = "english"));
        await using var sp = sc.BuildServiceProvider();

        var engine = sp.GetRequiredService<IFerretEngine>();
        var csb = new NpgsqlConnectionStringBuilder(_fx.ConnectionString) { PersistSecurityInfo = true };
        await using var session = new DapperSession(
            ct => Task.FromResult<DbConnection>(new NpgsqlConnection(csb.ConnectionString)),
            sp.GetRequiredService<ISqlDialect>());

        // Declared last so a failing test rolls the edit back first, releasing the reindex.
        await using var edit = new NpgsqlConnection(_fx.ConnectionString);
        await edit.OpenAsync();
        await using var tx = await edit.BeginTransactionAsync();
        await using (var update = edit.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = $"UPDATE {ReindexTestSchema.SourceTable} SET title = 'zebra' WHERE id = 2;";
            await update.ExecuteNonQueryAsync();
        }

        var reindex = engine.ReindexAsync<ReindexDoc>(
            session, "content", new ReindexOptions { BatchSize = 100 }, CancellationToken.None);

        // With nowhere to re-enqueue the held owner, the batch waits for the edit...
        await using (var probe = conn.CreateCommand())
        {
            probe.CommandText = """
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                               WHERE wait_event_type = 'Lock' AND query LIKE '%FOR SHARE%');
                """;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!(await probe.ExecuteScalarAsync() is true))
            {
                sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the batch should wait on the held owner");
                reindex.IsCompleted.Should().BeFalse("the batch must not finish while the owner is held");
                await Task.Delay(20);
            }
        }

        // ...and once it commits, indexes its committed text rather than the text before it.
        await tx.CommitAsync();
        await reindex.WaitAsync(TimeSpan.FromSeconds(10));

        await using var check = conn.CreateCommand();
        check.CommandText = $"""
            SELECT count(*), count(*) FILTER (WHERE id = 2 AND content_tsv @@ to_tsquery('english', 'zebra'))
            FROM {ReindexTestSchema.SidecarTable};
            """;
        await using var reader = await check.ExecuteReaderAsync();
        await reader.ReadAsync();
        reader.GetInt64(0).Should().Be(3);
        reader.GetInt64(1).Should().Be(1);
    }
}
