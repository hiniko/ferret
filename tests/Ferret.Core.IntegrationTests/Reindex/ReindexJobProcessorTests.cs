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

    // The owner sync trigger plus an empty jobs queue: the setup a worker batch races against.
    private static async Task InstallSyncTriggerAsync(NpgsqlConnection conn)
    {
        await using var ddl = conn.CreateCommand();
        ddl.CommandText =
            FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
                ReindexTestSchema.SidecarTable, null, ReindexTestSchema.SourceTable, null,
                ReindexTestSchema.IdColumn, "reindex_docs_race_sync", "reindex_docs_race_sync",
                ReindexTestSchema.ColumnSuffix, ReindexTestSchema.Groups()) +
            FullTextDdlBuilder.EnsureReindexJobsTable("public") +
            "DELETE FROM ferret_reindex_jobs WHERE entity = 'public.reindex_docs';";
        await ddl.ExecuteNonQueryAsync();
    }

    private static async Task<NpgsqlTransaction> OpenEditAsync(NpgsqlConnection conn, string sql)
    {
        var tx = await conn.BeginTransactionAsync();
        await using var edit = conn.CreateCommand();
        edit.Transaction = tx;
        edit.CommandText = sql;
        await edit.ExecuteNonQueryAsync();
        return tx;
    }

    private async Task<List<string>> PendingOwnersAsync()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_id FROM ferret_reindex_jobs WHERE entity = 'public.reindex_docs' AND status = 'pending' ORDER BY last_id;";
        var keys = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            keys.Add(reader.GetString(0));
        return keys;
    }

    private async Task<int> DrainAsync()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        return await new ReindexJobProcessor("public").DrainAsync(
            conn, TimeSpan.FromMinutes(5), job => Request() with { JobGroup = job.Group }, CancellationToken.None);
    }

    private async Task<bool> SidecarMatchesAsync(long id, string term)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await using var check = conn.CreateCommand();
        check.CommandText = $"SELECT coalesce(content_tsv @@ to_tsquery('english', @term), false) FROM {ReindexTestSchema.SidecarTable} WHERE id = @id;";
        check.Parameters.AddWithValue("term", term);
        check.Parameters.AddWithValue("id", id);
        return await check.ExecuteScalarAsync() is true;
    }

    // The worker must never wait on an owner row another transaction holds.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RunTargeted_skips_an_owner_being_edited_and_requeues_it_so_the_edit_is_indexed()
    {
        await using var owner = new NpgsqlConnection(_fx.ConnectionString);
        await owner.OpenAsync();
        await ReindexTestSchema.ResetAsync(owner);
        await InstallSyncTriggerAsync(owner);
        await ReindexTestSchema.SeedAsync(owner, 1);

        // The owner edit is open: it holds the owner row, and its sync trigger the sidecar row.
        // Declared before the edit so a failing test rolls the edit back (disposed first)
        // instead of hanging while the worker waits on it.
        await using var worker = new NpgsqlConnection(_fx.ConnectionString);
        await worker.OpenAsync();
        await using var tx = await OpenEditAsync(owner, $"UPDATE {ReindexTestSchema.SourceTable} SET title = 'zebra' WHERE id = 1;");

        // The queued job for that owner runs now. Before the fix its recompute read the old
        // title, waited on the sidecar row and, once the edit committed, wrote the old title back.
        var request = Request() with { Targeted = true, StartAfterId = 1L, JobGroup = "content", RequeueSkipped = true };
        await new ReindexJobProcessor("public").RunRangeAsync(worker, request, null, CancellationToken.None)
            .WaitAsync(NoWait);

        (await PendingOwnersAsync()).Should().Equal("1");

        await tx.CommitAsync();
        (await DrainAsync()).Should().Be(1);

        (await SidecarMatchesAsync(1, "zebra")).Should().BeTrue("the edit's text must survive the worker");
        (await PendingOwnersAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RunRange_indexes_the_owners_it_locks_and_requeues_one_being_edited()
    {
        await using var owner = new NpgsqlConnection(_fx.ConnectionString);
        await owner.OpenAsync();
        await ReindexTestSchema.ResetAsync(owner);
        await ReindexTestSchema.SeedAsync(owner, 10);
        await InstallSyncTriggerAsync(owner); // after seeding: the sidecar starts empty

        // Declared before the edit so a failing test rolls the edit back (disposed first)
        // instead of hanging while the worker waits on it.
        await using var worker = new NpgsqlConnection(_fx.ConnectionString);
        await worker.OpenAsync();
        await using var tx = await OpenEditAsync(owner, $"UPDATE {ReindexTestSchema.SourceTable} SET title = 'zebra' WHERE id = 5;");

        var lastId = await new ReindexJobProcessor("public")
            .RunRangeAsync(worker, Request() with { JobGroup = "content", RequeueSkipped = true }, null, CancellationToken.None)
            .WaitAsync(NoWait);

        Convert.ToInt64(lastId).Should().Be(10L, "the cursor covers the skipped owner too");
        (await PendingOwnersAsync()).Should().Equal("5");
        await using (var probe = new NpgsqlConnection(_fx.ConnectionString))
        {
            await probe.OpenAsync();
            await using var ids = probe.CreateCommand();
            ids.CommandText = $"SELECT array_agg(id ORDER BY id) FROM {ReindexTestSchema.SidecarTable};";
            ((long[])(await ids.ExecuteScalarAsync())!).Should().Equal(1, 2, 3, 4, 6, 7, 8, 9, 10);
        }

        await tx.CommitAsync();
        (await DrainAsync()).Should().Be(1);

        (await SidecarMatchesAsync(5, "zebra")).Should().BeTrue();
        (await SidecarMatchesAsync(6, "title")).Should().BeTrue();
    }

    [Fact]
    public async Task RunRange_does_not_wait_on_or_deadlock_with_an_app_update_of_a_non_indexed_column()
    {
        await using var app = new NpgsqlConnection(_fx.ConnectionString);
        await app.OpenAsync();
        await ReindexTestSchema.ResetAsync(app);
        await InstallSyncTriggerAsync(app);
        await ReindexTestSchema.SeedAsync(app, 1000);

        // The app updates a column no group indexes (no sync trigger fires, but it holds the
        // row), then later a row earlier in key order inside the same worker batch.
        // Declared before the edit so a failing test rolls the edit back (disposed first)
        // instead of hanging while the worker waits on it.
        await using var worker = new NpgsqlConnection(_fx.ConnectionString);
        await worker.OpenAsync();
        await using var tx = await OpenEditAsync(app, $"UPDATE {ReindexTestSchema.SourceTable} SET note = 'x' WHERE id = 700;");

        await new ReindexJobProcessor("public")
            .RunRangeAsync(worker, Request() with { BatchSize = 1000, JobGroup = "content", RequeueSkipped = true }, null, CancellationToken.None)
            .WaitAsync(NoWait);

        (await PendingOwnersAsync()).Should().Equal("700");

        await using (var second = NoteUpdate(app, tx, 300))
            await second.ExecuteNonQueryAsync().WaitAsync(NoWait);
        await tx.CommitAsync();

        (await DrainAsync()).Should().Be(1);
        (await PendingOwnersAsync()).Should().BeEmpty();
        (await SidecarMatchesAsync(700, "title")).Should().BeTrue();
    }

    private static NpgsqlCommand NoteUpdate(NpgsqlConnection conn, NpgsqlTransaction tx, long id)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE {ReindexTestSchema.SourceTable} SET note = 'y' WHERE id = {id};";
        return cmd;
    }

    [Fact]
    public async Task RunRange_refreshes_an_owner_table_with_a_not_null_domain_column()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await using (var ddl = conn.CreateCommand())
        {
            // The refresh must read the locked keys without building whole owner rows: a
            // NOT NULL domain column rejects the NULL every non-key column would get.
            ddl.CommandText = $"""
                DROP DOMAIN IF EXISTS reindex_nn_text CASCADE;
                CREATE DOMAIN reindex_nn_text AS text NOT NULL;
                ALTER TABLE {ReindexTestSchema.SourceTable} ADD COLUMN tag reindex_nn_text NOT NULL DEFAULT 'x';
                """;
            await ddl.ExecuteNonQueryAsync();
        }
        await ReindexTestSchema.SeedAsync(conn, 3);

        await new ReindexJobProcessor("public").RunRangeAsync(conn, Request(), null, CancellationToken.None);

        await using var check = conn.CreateCommand();
        check.CommandText = $"SELECT count(*) FROM {ReindexTestSchema.SidecarTable} WHERE content_tsv IS NOT NULL;";
        ((long)(await check.ExecuteScalarAsync())!).Should().Be(3);
    }

    [Fact]
    public async Task Drain_keeps_a_requeued_owner_job_when_a_failed_range_job_resumes_from_its_key()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 5);
        await InstallSyncTriggerAsync(conn); // after seeding: the sidecar starts empty

        // A range job that failed with its cursor at 3, and the targeted job a batch requeued
        // for owner 3 (held at the time, e.g. by an edit of a non-indexed column). Both carry
        // last_id '3', but the range job resumes after 3, so only the targeted job indexes 3.
        await using (var jobs = conn.CreateCommand())
        {
            jobs.CommandText = """
                INSERT INTO ferret_reindex_jobs (entity, group_name, status, batch_size, last_id) VALUES
                    ('public.reindex_docs', 'content', 'failed', 100, '3'),
                    ('public.reindex_docs', 'content', 'pending', 0, '3');
                """;
            await jobs.ExecuteNonQueryAsync();
        }

        (await DrainAsync()).Should().Be(2);

        await using var ids = conn.CreateCommand();
        ids.CommandText = $"SELECT array_agg(id ORDER BY id) FROM {ReindexTestSchema.SidecarTable};";
        ((long[])(await ids.ExecuteScalarAsync())!).Should().Equal(3, 4, 5);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("running")] // a stale claim: the worker died mid-job
    public async Task Drain_retries_a_targeted_job_as_targeted_and_refreshes_its_owner(string status)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await ReindexTestSchema.ResetAsync(conn);
        await ReindexTestSchema.SeedAsync(conn, 5);
        await InstallSyncTriggerAsync(conn); // after seeding: the sidecar starts empty

        // A targeted job for owner 3 (batch_size 0, as triggers and requeues enqueue it) that
        // failed, or whose claim went stale. Retried as a range job it would resume after 3.
        await using (var jobs = conn.CreateCommand())
        {
            jobs.CommandText = """
                INSERT INTO ferret_reindex_jobs (entity, group_name, status, batch_size, last_id, started_at)
                VALUES ('public.reindex_docs', 'content', @status, 0, '3', now() - interval '1 hour');
                """;
            jobs.Parameters.AddWithValue("status", status);
            await jobs.ExecuteNonQueryAsync();
        }

        (await DrainAsync()).Should().Be(1);

        await using var ids = conn.CreateCommand();
        ids.CommandText = $"SELECT array_agg(id ORDER BY id) FROM {ReindexTestSchema.SidecarTable};";
        ((long[])(await ids.ExecuteScalarAsync())!).Should().Equal(3);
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
