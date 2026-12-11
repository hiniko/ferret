using System.Diagnostics;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Engine.Reindex;
using Ferret.Core.IntegrationTests.Fixtures;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Reindex;

[Collection("postgres")]
public class ReindexJobProcessorTests
{
    private readonly PostgresFixture _fx;

    public ReindexJobProcessorTests(PostgresFixture fx) => _fx = fx;

    private static ReindexRangeRequest Request() => new()
    {
        SidecarTable  = ReindexTestSchema.SidecarTable,
        SidecarSchema = null,
        SourceTable   = ReindexTestSchema.SourceTable,
        SourceSchema  = null,
        IdColumn      = ReindexTestSchema.IdColumn,
        ColumnSuffix  = ReindexTestSchema.ColumnSuffix,
        Groups        = ReindexTestSchema.Groups(),
        BatchSize     = 100,
        BatchDelay    = TimeSpan.Zero,
    };

    [Fact]
    public async Task RunRange_populates_sidecar_in_batches()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 250);

        var committed = new List<object>();
        var batchActivities = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == "Ferret.Core",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                if (a.OperationName == "ferret.reindex.batch")
                    Interlocked.Increment(ref batchActivities);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var processor = new ReindexJobProcessor("public");
        var lastId = await processor.RunRangeAsync(
            conn, Request(), id => { committed.Add(id); return Task.CompletedTask; }, CancellationToken.None);

        // 250 rows, batch 100 => 3 batches
        committed.Should().HaveCount(3);
        committed.Select(Convert.ToInt64).Should().Equal(100L, 200L, 250L);
        batchActivities.Should().Be(3);

        // last_id = max key
        Convert.ToInt64(lastId).Should().Be(250L);

        // every row indexed, no gaps / dupes
        await using var check = conn.CreateCommand();
        check.CommandText = $"""
            SELECT count(*),
                   count(*) FILTER (WHERE content_tsv IS NULL),
                   (SELECT count(*) FROM (SELECT id FROM {ReindexTestSchema.SidecarTable} GROUP BY id HAVING count(*) > 1) d)
            FROM {ReindexTestSchema.SidecarTable};
            """;
        await using var reader = await check.ExecuteReaderAsync();
        await reader.ReadAsync();
        reader.GetInt64(0).Should().Be(250);
        reader.GetInt64(1).Should().Be(0);
        reader.GetInt64(2).Should().Be(0);
    }

    [Fact]
    public async Task RunTargeted_waits_for_a_concurrent_owner_edit_and_indexes_its_text()
    {
        await using var owner = new NpgsqlConnection(_fx.ConnectionString);
        await owner.OpenAsync();
        await ReindexTestSchema.ResetAsync(owner);
        await using (var ddl = owner.CreateCommand())
        {
            ddl.CommandText = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
                ReindexTestSchema.SidecarTable, null, ReindexTestSchema.SourceTable, null,
                ReindexTestSchema.IdColumn, "reindex_docs_race_sync", "reindex_docs_race_sync",
                ReindexTestSchema.ColumnSuffix, ReindexTestSchema.Groups());
            await ddl.ExecuteNonQueryAsync();
        }
        await ReindexTestSchema.SeedAsync(owner, 1);

        // The owner edit is open: its sync trigger has upserted (and locked) the sidecar row.
        await using var tx = await owner.BeginTransactionAsync();
        await using (var edit = owner.CreateCommand())
        {
            edit.Transaction = tx;
            edit.CommandText = $"UPDATE {ReindexTestSchema.SourceTable} SET title = 'zebra' WHERE id = 1;";
            await edit.ExecuteNonQueryAsync();
        }

        await using var worker = new NpgsqlConnection(_fx.ConnectionString);
        await worker.OpenAsync();
        var request = Request() with { Targeted = true, StartAfterId = 1L };
        var job = new ReindexJobProcessor("public").RunRangeAsync(worker, request, null, CancellationToken.None);

        // Commit only once the worker's recompute is blocked behind the open edit.
        await using (var probe = new NpgsqlConnection(_fx.ConnectionString))
        {
            await probe.OpenAsync();
            await using var waiting = probe.CreateCommand();
            waiting.CommandText = "SELECT wait_event_type = 'Lock' FROM pg_stat_activity WHERE pid = @pid;";
            waiting.Parameters.AddWithValue("pid", worker.ProcessID);
            var sw = Stopwatch.StartNew();
            while (!(await waiting.ExecuteScalarAsync() is true))
            {
                sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the worker should block on the open owner edit");
                await Task.Delay(20);
            }
        }
        await tx.CommitAsync();
        await job;

        await using var check = owner.CreateCommand();
        check.CommandText = $"SELECT content_tsv @@ to_tsquery('english', 'zebra') FROM {ReindexTestSchema.SidecarTable} WHERE id = 1;";
        (await check.ExecuteScalarAsync()).Should().Be(true, "the worker must not overwrite the committed edit with the text it read before it");
    }

    [Fact]
    public async Task RunRange_empty_table_runs_zero_batches()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);

        var committed = new List<object>();
        var processor = new ReindexJobProcessor("public");
        var lastId = await processor.RunRangeAsync(
            conn, Request(), id => { committed.Add(id); return Task.CompletedTask; }, CancellationToken.None);

        committed.Should().BeEmpty();
        lastId.Should().BeNull();

        await using var check = conn.CreateCommand();
        check.CommandText = $"SELECT count(*) FROM {ReindexTestSchema.SidecarTable};";
        var n = (long)(await check.ExecuteScalarAsync())!;
        n.Should().Be(0);
    }
}
