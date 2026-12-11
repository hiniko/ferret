using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace Ferret.Migrations.Tests.Handlers;

public class FullTextOperationHandlerTests
{
    private static SearchableMigrationOperationHandler Handler() =>
        new SearchableMigrationOperationHandler();

    [Fact]
    public void New_entity_emits_EnsureSidecarTable_then_CreateGroup_per_group()
    {
        var source = ModelFixtures.EmptyModel();
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup());

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        ops.Should().HaveCount(2);
        ops[0].Should().BeOfType<EnsureSidecarTableOperation>()
            .Which.SidecarTable.Should().Be("articles_search");
        var create = ops[1].Should().BeOfType<CreateFullTextGroupOperation>().Subject;
        create.Group.Name.Should().Be("default");
        create.SidecarTable.Should().Be("articles_search");
        create.SourceTable.Should().Be("articles");
        create.ColumnSuffix.Should().Be("_tsv");
        create.ReindexMode.Should().Be(ReindexMode.Inline);
    }

    [Fact]
    public void Removed_entity_emits_single_DropSidecarTable()
    {
        var source = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup());
        var target = ModelFixtures.EmptyModel();

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        var drop = ops.Should().ContainSingle().Which.Should().BeOfType<DropSidecarTableOperation>().Subject;
        drop.SidecarTable.Should().Be("articles_search");
        drop.SourceTable.Should().Be("articles");
    }

    [Fact]
    public void Changed_group_emits_AlterFullTextGroupOperation()
    {
        var source = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup(fullTextConfig: "english"));
        var changed = ModelFixtures.OneGroup(fullTextConfig: "simple");
        var target = ModelFixtures.ModelWithGroups(changed);

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        ops.Should().HaveCount(1);
        var alter = ops[0].Should().BeOfType<AlterFullTextGroupOperation>().Subject;
        alter.Group.Name.Should().Be("default");
        alter.Group.FullTextConfig.Should().Be("simple");
    }

    [Fact]
    public void Adding_property_with_new_joined_table_emits_CreateJoinedTableTriggerOperation()
    {
        var source = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup());
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.GroupWithJoinedTables("comments"));

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        var create = ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        create.JoinedTable.Should().Be("comments");
        create.SourceTable.Should().Be("articles");
        create.SidecarTable.Should().Be("articles_search");
        create.IdColumn.Should().Be("id");
        ops.OfType<DropJoinedTableTriggerOperation>().Should().BeEmpty();
    }

    [Fact]
    public void Removing_last_property_referencing_joined_table_emits_DropJoinedTableTriggerOperation()
    {
        var source = ModelFixtures.ModelWithGroups(ModelFixtures.GroupWithJoinedTables("comments"));
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup());

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        var drop = ops.OfType<DropJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        drop.JoinedTable.Should().Be("comments");
        drop.SourceTable.Should().Be("articles");
        drop.SidecarTable.Should().Be("articles_search");
        ops.OfType<CreateJoinedTableTriggerOperation>().Should().BeEmpty();
    }

    [Fact]
    public void Owner_local_only_change_emits_no_joined_table_trigger_ops()
    {
        var source = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup(fullTextConfig: "english"));
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup(fullTextConfig: "simple"));

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        ops.OfType<CreateJoinedTableTriggerOperation>().Should().BeEmpty();
        ops.OfType<DropJoinedTableTriggerOperation>().Should().BeEmpty();
    }

    [Fact]
    public void Inline_joined_group_prepends_EnsureReindexJobsTableOperation()
    {
        // A default-Inline cross-entity group still emits a joined-table trigger
        // whose body INSERTs into ferret_reindex_jobs. The jobs table must be
        // ensured even though no group uses a non-Inline reindex mode.
        var source = ModelFixtures.EmptyModel();
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.GroupWithJoinedTables("comments"));

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle()
            .Which.JoinedTable.Should().Be("comments");
        ops.Should().ContainSingle(o => o is EnsureReindexJobsTableOperation);
        var jobsIndex = ops.ToList().FindIndex(o => o is EnsureReindexJobsTableOperation);
        var triggerIndex = ops.ToList().FindIndex(o => o is CreateJoinedTableTriggerOperation);
        jobsIndex.Should().BeLessThan(triggerIndex);
    }

    [Fact]
    public void NonInline_reindex_mode_prepends_EnsureReindexJobsTableOperation()
    {
        var source = ModelFixtures.EmptyModel();
        var target = ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup(reindex: ReindexMode.Concurrent));

        var ops = Handler().GetOperations(source, target, Array.Empty<MigrationOperation>());

        ops.Should().HaveCount(3);
        ops[0].Should().BeOfType<EnsureReindexJobsTableOperation>();
        ops[1].Should().BeOfType<EnsureSidecarTableOperation>();
        var create = ops[2].Should().BeOfType<CreateFullTextGroupOperation>().Subject;
        create.ReindexMode.Should().Be(ReindexMode.Concurrent);
    }

    // ── [SearchJoin(Sync = Inline)] (#37) ─────────────────────────────────────

    private static FullTextEntityGroupsDto Joined(JoinSyncMode sync, string config = "english") =>
        ModelFixtures.GroupWithJoinedTables(sync, config, "comments");

    [Fact]
    public void Inline_join_emits_inline_trigger_carrying_groups_and_needs_no_jobs_table()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.EmptyModel(), ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline)),
            Array.Empty<MigrationOperation>());

        var create = ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        create.Sync.Should().Be(JoinSyncMode.Inline);
        create.KeyColumns.Should().Equal("id");
        create.ColumnSuffix.Should().Be("_tsv");
        create.AllGroups.Should().ContainSingle().Which.Name.Should().Be("default");
        // Inline triggers never write ferret_reindex_jobs and the group reindex mode is Inline.
        ops.Should().NotContain(o => o is EnsureReindexJobsTableOperation);
    }

    [Fact]
    public void Switching_queued_to_inline_drops_queued_trigger_then_creates_inline_one()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued)),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline)),
            Array.Empty<MigrationOperation>()).ToList();

        // The group annotation changed, so the owner sync trigger is rebuilt too.
        ops.OfType<AlterFullTextGroupOperation>().Should().ContainSingle();
        var drop = ops.OfType<DropJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        drop.Sync.Should().Be(JoinSyncMode.Queued);
        drop.JoinedTable.Should().Be("comments");
        var create = ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        create.Sync.Should().Be(JoinSyncMode.Inline);
        ops.IndexOf(drop).Should().BeLessThan(ops.IndexOf(create));
    }

    [Fact]
    public void Switching_inline_to_queued_drops_inline_triggers_then_creates_queued_one()
    {
        // The down migration of a queued->inline switch is this diff.
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline)),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued)),
            Array.Empty<MigrationOperation>()).ToList();

        var drop = ops.OfType<DropJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        drop.Sync.Should().Be(JoinSyncMode.Inline);
        var create = ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle().Subject;
        create.Sync.Should().Be(JoinSyncMode.Queued);
        ops.IndexOf(drop).Should().BeLessThan(ops.IndexOf(create));
        ops.Should().Contain(o => o is EnsureReindexJobsTableOperation);
    }

    [Fact]
    public void Inline_trigger_is_rebuilt_when_the_entity_groups_change()
    {
        // The inline trigger embeds every group's tsvector expression.
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline, "english")),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline, "simple")),
            Array.Empty<MigrationOperation>());

        ops.OfType<CreateJoinedTableTriggerOperation>().Should().ContainSingle()
            .Which.AllGroups.Single().FullTextConfig.Should().Be("simple");
    }

    [Fact]
    public void Unchanged_inline_entity_emits_no_operations()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline)),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Inline)),
            Array.Empty<MigrationOperation>());

        ops.Should().BeEmpty();
    }

    [Fact]
    public void Queued_trigger_is_not_rebuilt_when_the_entity_groups_change()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued, "english")),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued, "simple")),
            Array.Empty<MigrationOperation>());

        ops.OfType<CreateJoinedTableTriggerOperation>().Should().BeEmpty();
        ops.OfType<DropJoinedTableTriggerOperation>().Should().BeEmpty();
    }

    [Fact]
    public void Queued_hop_annotation_json_is_unchanged_and_inline_hop_records_sync()
    {
        // Existing snapshots stay byte-identical; only inline hops carry the new field.
        var queued = System.Text.Json.JsonSerializer.Serialize(Joined(JoinSyncMode.Queued));
        var inline = System.Text.Json.JsonSerializer.Serialize(Joined(JoinSyncMode.Inline));

        queued.Should().NotContain("\"Sync\"");
        inline.Should().Contain("\"Sync\":1");
        System.Text.Json.JsonSerializer.Deserialize<FullTextEntityGroupsDto>(inline)!
            .Groups[0].Properties[1].Join!.Hops[0].ToDomain().Sync.Should().Be(JoinSyncMode.Inline);
    }

    [Theory]
    [InlineData(JoinSyncMode.Queued)]
    [InlineData(JoinSyncMode.Inline)]
    public void Older_sync_revision_recreates_the_owner_trigger_of_a_joined_entity_only(JoinSyncMode sync)
    {
        var current = Joined(sync) with { SyncRevision = FullTextEntityGroupsDto.CurrentSyncRevision };

        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(sync)),
            ModelFixtures.ModelWithGroups(current),
            Array.Empty<MigrationOperation>());

        // No backfill, no reindex, no joined-trigger rebuild: the owner trigger only.
        var recreate = ops.Should().ContainSingle().Which.Should().BeOfType<RecreateSyncTriggerOperation>().Subject;
        recreate.SourceTable.Should().Be("articles");
        recreate.AllGroups.Single().Name.Should().Be("default");
    }

    [Fact]
    public void Older_sync_revision_emits_nothing_for_an_entity_without_joins()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup()),
            ModelFixtures.ModelWithGroups(ModelFixtures.OneGroup() with { SyncRevision = FullTextEntityGroupsDto.CurrentSyncRevision }),
            Array.Empty<MigrationOperation>());

        ops.Should().BeEmpty();
    }

    [Fact]
    public void Older_sync_revision_with_a_group_change_relies_on_the_group_op()
    {
        var ops = Handler().GetOperations(
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued, "english")),
            ModelFixtures.ModelWithGroups(Joined(JoinSyncMode.Queued, "simple") with { SyncRevision = FullTextEntityGroupsDto.CurrentSyncRevision }),
            Array.Empty<MigrationOperation>());

        ops.OfType<AlterFullTextGroupOperation>().Should().ContainSingle();
        ops.OfType<RecreateSyncTriggerOperation>().Should().BeEmpty();
    }
}
