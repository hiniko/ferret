using Ferret.Core.Backends.FullText;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Backends.FullText;

// [SearchJoin(Sync = JoinSyncMode.Inline)] (#37): joined-table writes refresh the owner's
// sidecar row in the writing transaction instead of enqueuing a reindex job.
public class FullTextInlineJoinSyncDdlTests
{
    private static JoinHop LinesHop(JoinSyncMode sync = JoinSyncMode.Inline) => new()
    {
        TableName = "order_lines", TableAlias = "ol1",
        ForeignKeyColumn = "order_id", EntityType = typeof(object),
        Cardinality = JoinCardinality.OneToMany, ForeignKeyOwningSide = false,
        Sync = sync,
    };

    private static JoinHop CustomerHop() => new()
    {
        TableName = "customers", TableAlias = "c1", Schema = "crm",
        ForeignKeyColumn = "customer_id", EntityType = typeof(object),
        Cardinality = JoinCardinality.ManyToOne, ForeignKeyOwningSide = true,
        ReferencedKeyColumn = "id",
        Sync = JoinSyncMode.Inline,
    };

    private static FullTextGroup Group(params JoinHop[] hops)
    {
        var props = new List<FullTextGroupProperty>
        {
            new() { PropertyName = "Title", ColumnName = "title", Weight = FullTextWeightBucket.A },
        };
        foreach (var hop in hops)
            props.Add(new FullTextGroupProperty
            {
                PropertyName = hop.TableName + "_text", ColumnName = hop.TableName == "customers" ? "name" : "sku",
                Weight = FullTextWeightBucket.B,
                Join = new JoinPath { Hops = [hop] },
            });
        return new FullTextGroup
        {
            Name = "content", FullTextConfig = "simple", Reindex = ReindexMode.Inline, Properties = props,
        };
    }

    private static string Inline(JoinHop hop, IReadOnlyList<FullTextGroup> groups, string triggerName = "orders__order_lines_ct_t") =>
        FullTextDdlBuilder.CreateInlineJoinSyncFunctionAndTriggers(
            joinedTable: hop.TableName, joinedSchema: hop.Schema,
            sidecarTable: "orders_search", sidecarSchema: null,
            ownerTable: "orders", ownerSchema: null,
            ownerKeyColumns: ["id"],
            joinPath: new JoinPath { Hops = [hop] },
            columnSuffix: "_tsv",
            groups: groups,
            functionName: "orders__order_lines_ct",
            triggerName: triggerName,
            functionSchema: null);

    // The SELECT list (key + every group's tsvector expression) of the per-owner reindex job.
    private static string ReindexSelectLine(IReadOnlyList<FullTextGroup> groups) =>
        FullTextDdlBuilder.BackfillBatch("orders_search", null, "orders", null, ["id"], "_tsv", groups, greaterThan: false)
            .Split('\n').Single(l => l.StartsWith("SELECT \"e\".", StringComparison.Ordinal));

    [Fact]
    public void One_to_many_emits_statement_triggers_with_transition_tables_per_event()
    {
        var sql = Inline(LinesHop(), [Group(LinesHop())]);

        sql.Should().Contain("CREATE OR REPLACE FUNCTION \"orders__order_lines_ct\"() RETURNS trigger");
        sql.Should().Contain("CREATE OR REPLACE TRIGGER \"orders__order_lines_ct_t_ins\"\nAFTER INSERT ON \"order_lines\"\nREFERENCING NEW TABLE AS \"_ferret_new\"\nFOR EACH STATEMENT");
        sql.Should().Contain("CREATE OR REPLACE TRIGGER \"orders__order_lines_ct_t_upd\"\nAFTER UPDATE ON \"order_lines\"\nREFERENCING OLD TABLE AS \"_ferret_old\" NEW TABLE AS \"_ferret_new\"\nFOR EACH STATEMENT");
        sql.Should().Contain("CREATE OR REPLACE TRIGGER \"orders__order_lines_ct_t_del\"\nAFTER DELETE ON \"order_lines\"\nREFERENCING OLD TABLE AS \"_ferret_old\"\nFOR EACH STATEMENT");
        sql.Should().NotContain("ferret_reindex_jobs");
        sql.Should().NotContain("FOR EACH ROW");
    }

    [Fact]
    public void One_to_many_refreshes_owners_from_new_and_old_child_fk()
    {
        var sql = Inline(LinesHop(), [Group(LinesHop())]);

        sql.Should().Contain("WHERE \"e\".\"id\" IN (SELECT \"order_id\" FROM \"_ferret_new\")");
        sql.Should().Contain("WHERE \"e\".\"id\" IN (SELECT \"order_id\" FROM \"_ferret_old\")");
        // UPDATE refreshes both the old and new parent, so moving a child refreshes A and B.
        sql.Should().Contain(
            "WHERE \"e\".\"id\" IN (SELECT \"order_id\" FROM \"_ferret_new\" UNION SELECT \"order_id\" FROM \"_ferret_old\")");
        sql.Should().Contain("INSERT INTO \"orders_search\" (\"id\", \"content_tsv\", \"updated_at\")");
        sql.Should().Contain("ON CONFLICT (\"id\") DO UPDATE SET");
        // Owners are locked in key order before the refresh so concurrent writers serialize.
        sql.Should().Contain(
            "PERFORM 1 FROM \"orders\" \"e\" WHERE \"e\".\"id\" IN (SELECT \"order_id\" FROM \"_ferret_new\") " +
            "ORDER BY \"e\".\"id\" FOR NO KEY UPDATE;");
    }

    [Fact]
    public void Refresh_uses_the_same_per_owner_sql_as_the_reindex_job()
    {
        var groups = new[] { Group(LinesHop()) };
        var sql = Inline(LinesHop(), groups);

        sql.Should().Contain(ReindexSelectLine(groups));
        sql.Should().Contain("LEFT JOIN \"order_lines\" \"ol1\" ON \"ol1\".\"order_id\" = \"e\".\"id\"");
        sql.Should().Contain("GROUP BY \"e\".\"id\"");
    }

    [Fact]
    public void Many_to_one_refreshes_owners_pointing_at_changed_referenced_rows()
    {
        var sql = Inline(CustomerHop(), [Group(CustomerHop())]);

        sql.Should().Contain("AFTER UPDATE ON \"crm\".\"customers\"");
        sql.Should().Contain("WHERE \"e\".\"customer_id\" IN (SELECT \"id\" FROM \"_ferret_new\")");
    }

    [Fact]
    public void Multi_hop_path_is_rejected()
    {
        var path = new JoinPath { Hops = [LinesHop(), CustomerHop()] };
        Action act = () => FullTextDdlBuilder.CreateInlineJoinSyncFunctionAndTriggers(
            "customers", "crm", "orders_search", null, "orders", null, ["id"], path, "_tsv",
            [Group(LinesHop())], "fn", "trg", null);
        act.Should().Throw<ArgumentException>().WithMessage("*one hop*");
    }

    [Fact]
    public void Trigger_names_past_the_postgres_identifier_limit_are_rejected()
    {
        // Postgres truncates identifiers to 63 bytes, which would collapse the _ins/_upd/_del names.
        Action act = () => Inline(LinesHop(), [Group(LinesHop())], triggerName: new string('t', 60));
        act.Should().Throw<ArgumentException>().WithMessage("*63*");
    }

    [Fact]
    public void Drop_removes_all_three_triggers_then_the_function()
    {
        var sql = FullTextDdlBuilder.DropInlineJoinSyncFunctionAndTriggers(
            "order_lines", null, null, "orders__order_lines_ct", "orders__order_lines_ct_t");

        sql.Should().Be(
            "DROP TRIGGER IF EXISTS \"orders__order_lines_ct_t_ins\" ON \"order_lines\";\n" +
            "DROP TRIGGER IF EXISTS \"orders__order_lines_ct_t_upd\" ON \"order_lines\";\n" +
            "DROP TRIGGER IF EXISTS \"orders__order_lines_ct_t_del\" ON \"order_lines\";\n" +
            "DROP FUNCTION IF EXISTS \"orders__order_lines_ct\"();\n");
    }

    [Fact]
    public void Owner_sync_trigger_recomputes_inline_groups_with_the_reindex_sql()
    {
        // Without this an owner-local edit would overwrite the group column with local-only
        // text and drop the inline-joined contribution until the next child write.
        var groups = new[] { Group(LinesHop()) };
        var sql = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            "orders_search", null, "orders", null, ["id"],
            "orders_search_sync", "orders_search_sync_t", "_tsv", groups);

        sql.Should().Contain(ReindexSelectLine(groups));
        sql.Should().Contain("WHERE \"e\".\"id\" = NEW.\"id\"");
        sql.Should().NotContain("VALUES (NEW.\"id\"");
        sql.Should().Contain("AFTER INSERT OR UPDATE OF \"title\"\n");
    }

    [Fact]
    public void Owner_sync_trigger_fires_on_owner_fk_change_for_inline_many_to_one()
    {
        var groups = new[] { Group(CustomerHop()) };
        var sql = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            "orders_search", null, "orders", null, ["id"],
            "orders_search_sync", "orders_search_sync_t", "_tsv", groups);

        sql.Should().Contain("AFTER INSERT OR UPDATE OF \"customer_id\", \"title\"\n");
    }

    [Fact]
    public void Owner_sync_trigger_share_locks_the_inline_many_to_one_row_before_refreshing()
    {
        // The owner's FK check only takes KEY SHARE, which does not wait for a concurrent
        // UPDATE of the referenced row; FOR SHARE does, so the refresh reads its committed text.
        var groups = new[] { Group(CustomerHop()) };
        var sql = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            "orders_search", null, "orders", null, ["id"],
            "orders_search_sync", "orders_search_sync_t", "_tsv", groups);

        const string Lock = "PERFORM 1 FROM \"crm\".\"customers\" WHERE \"id\" = NEW.\"customer_id\" FOR SHARE;";
        sql.Should().Contain(Lock);
        sql.IndexOf(Lock, StringComparison.Ordinal).Should().BeLessThan(sql.IndexOf("INSERT INTO", StringComparison.Ordinal));

        var oneToMany = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            "orders_search", null, "orders", null, ["id"],
            "orders_search_sync", "orders_search_sync_t", "_tsv", [Group(LinesHop())]);
        oneToMany.Should().NotContain("FOR SHARE");
    }

    [Fact]
    public void Owner_sync_trigger_recomputes_queued_joined_groups_with_the_reindex_sql()
    {
        // A queued join is only refreshed by a reindex job, and an owner write enqueues none, so
        // a local-only upsert would drop the joined text until some child row changed.
        var queued = Group(LinesHop(JoinSyncMode.Queued));
        var local = new FullTextGroup
        {
            Name = "meta", FullTextConfig = "simple", Reindex = ReindexMode.Inline,
            Properties = [new() { PropertyName = "Ref", ColumnName = "ref", Weight = FullTextWeightBucket.A }],
        };

        var mixed = FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            "orders_search", null, "orders", null, ["id"],
            "orders_search_sync", "orders_search_sync_t", "_tsv", [queued, local]);

        // local group: VALUES upsert; queued joined group: the per-owner reindex SQL.
        mixed.Should().Contain("INSERT INTO \"orders_search\" (\"id\", \"meta_tsv\", \"updated_at\")");
        mixed.Should().Contain("VALUES (NEW.\"id\"");
        mixed.Should().Contain(ReindexSelectLine([queued]));
        mixed.Should().Contain("WHERE \"e\".\"id\" = NEW.\"id\"");
        mixed.Should().Contain("AFTER INSERT OR UPDATE OF \"ref\", \"title\"\n");
        // No row lock: a racing child write enqueues a job whose later recompute heals the row.
        mixed.Should().NotContain("FOR SHARE");
    }
}
