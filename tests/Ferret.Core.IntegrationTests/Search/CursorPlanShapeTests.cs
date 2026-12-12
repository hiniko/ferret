using System.Text.RegularExpressions;
using Ferret.Abstractions;
using Ferret.Core.Engine.Cursor;
using Ferret.Core.IntegrationTests.Fixtures;
using Ferret.Core.Sql;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace Ferret.Core.IntegrationTests.Search;

/// <summary>
/// Each branch of a nullable-column cursor page must be an index range read, chosen by the planner on its own
/// (no <c>enable_seqscan = off</c>): seed, ANALYZE, EXPLAIN, like TrigramQueryPlanTests.
/// </summary>
[Collection("postgres")]
public class CursorPlanShapeTests
{
    private readonly PostgresFixture _fx;

    public CursorPlanShapeTests(PostgresFixture fx) => _fx = fx;

    [SearchableEntity(Table = "cursor_plan")]
    public sealed class Row : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
    }

    [SearchableEntity(Table = "cursor_plan_nl")]
    public sealed class GroupedRow : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Sortable] public int Grp { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
    }

    /// <summary>
    /// Non-leading nullable column: the documented advice is two partial indexes, one per NULL-pure branch.
    /// Each branch must use its own partial index (mutation-checked: a plain (grp, due, id) index or no index fails).
    /// </summary>
    [Fact]
    public async Task Non_leading_nullable_uses_the_two_partial_indexes()
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await Exec(conn, "DROP TABLE IF EXISTS cursor_plan_nl");
        await Exec(conn, "CREATE TABLE cursor_plan_nl (id uuid primary key, grp int not null, due int null)");
        // 100 groups of 2000 rows; NULL dues (2%) all in the last group, anchor in group 10.
        await Exec(conn,
            "INSERT INTO cursor_plan_nl SELECT gen_random_uuid(), g / 2000 + 1, " +
            "CASE WHEN g >= 196000 AND g % 50 = 0 THEN NULL ELSE g END FROM generate_series(0, 199999) g");
        await Exec(conn, "CREATE INDEX cursor_plan_nl_null ON cursor_plan_nl (grp, due, id) WHERE due IS NULL");
        await Exec(conn, "CREATE INDEX cursor_plan_nl_notnull ON cursor_plan_nl (grp, due, id) WHERE due IS NOT NULL");
        await Exec(conn, "ANALYZE cursor_plan_nl");

        var meta = EntityMetadata.From(
            EntityRegistry.Build([typeof(GroupedRow)], new SnakeCaseNamingStrategy()).Get<GroupedRow>(), new PostgresDialect());
        var sort = PagedSqlBuilder.EnsureTiebreaker(meta,
        [
            new SortClause { Field = "Grp", Direction = SortDirection.Ascending },
            new SortClause { Field = "Due", Direction = SortDirection.Ascending },
        ]);

        await using var find = conn.CreateCommand();
        find.CommandText = "SELECT id FROM cursor_plan_nl WHERE grp = 10 AND due = 18000";
        var id = (Guid)(await find.ExecuteScalarAsync())!;
        var payload = new CursorPayload { SortKeys = ["10", "18000"], PrimaryKeys = [id.ToString("N")], Fingerprint = "fp" };

        var page = PagedSqlBuilder.BuildCursorPage(meta, null, sort, payload, CursorDirection.Forward, 21);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN (FORMAT TEXT) " + page.Sql;
        for (var i = 0; i < page.Parameters.Count; i++)
            cmd.AddParameter($"@p{i}", page.Parameters[i]);
        var lines = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) lines.Add(r.GetString(0));
        var plan = string.Join('\n', lines);

        plan.Should().NotContain("Seq Scan", plan);
        Regex.IsMatch(plan, @"Index (Only )?Scan using cursor_plan_nl_null\b").Should().BeTrue(plan);
        Regex.IsMatch(plan, @"Index (Only )?Scan using cursor_plan_nl_notnull\b").Should().BeTrue(plan);
    }

    [Theory]
    [InlineData("Due+", "value", "Forward", 2)]
    [InlineData("Due-", "value", "Forward", 2)]
    [InlineData("Due+", "null", "Backward", 2)]
    [InlineData("Due+", "none", "Forward", 2)]
    [InlineData("Due+", "null", "Forward", 1)]
    public async Task Every_branch_is_an_index_range_read(string sort, string anchor, string dir, int branches)
    {
        await using var conn = new NpgsqlConnection(_fx.ConnectionString);
        await conn.OpenAsync();
        await Exec(conn, "DROP TABLE IF EXISTS cursor_plan");
        await Exec(conn, "CREATE TABLE cursor_plan (id uuid primary key, due int null)");
        await Exec(conn,
            "INSERT INTO cursor_plan SELECT gen_random_uuid(), CASE WHEN g % 10 = 0 THEN NULL ELSE g END " +
            "FROM generate_series(1, 20000) g");
        await Exec(conn, "CREATE INDEX cursor_plan_due_id ON cursor_plan (due, id)");
        await Exec(conn, "ANALYZE cursor_plan");

        var meta = EntityMetadata.From(
            EntityRegistry.Build([typeof(Row)], new SnakeCaseNamingStrategy()).Get<Row>(), new PostgresDialect());
        var clause = new SortClause
        {
            Field = "Due",
            Direction = sort.EndsWith('-') ? SortDirection.Descending : SortDirection.Ascending,
        };

        CursorPayload? payload = null;
        if (anchor != "none")
        {
            await using var find = conn.CreateCommand();
            find.CommandText = anchor == "value"
                ? "SELECT id FROM cursor_plan WHERE due = 10001"
                : "SELECT id FROM cursor_plan WHERE due IS NULL ORDER BY id LIMIT 1";
            var id = (Guid)(await find.ExecuteScalarAsync())!;
            payload = new CursorPayload
            {
                SortKeys = [anchor == "value" ? "10001" : null],
                PrimaryKeys = [id.ToString("N")],
                Fingerprint = "fp",
            };
        }

        var page = PagedSqlBuilder.BuildCursorPage(
            meta, null, PagedSqlBuilder.EnsureTiebreaker(meta, [clause]), payload, Enum.Parse<CursorDirection>(dir), 21);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN (FORMAT TEXT) " + page.Sql;
        for (var i = 0; i < page.Parameters.Count; i++)
            cmd.AddParameter($"@p{i}", page.Parameters[i]);
        var lines = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) lines.Add(r.GetString(0));
        var plan = string.Join('\n', lines);

        plan.Should().NotContain("Seq Scan", plan);
        Regex.Matches(plan, @"Index (Only )?Scan( Backward)? using cursor_plan_due_id").Count
            .Should().Be(branches, plan);
    }

    private static async Task Exec(NpgsqlConnection conn, string sql)
    {
        await using var c = conn.CreateCommand();
        c.CommandText = sql;
        await c.ExecuteNonQueryAsync();
    }
}
