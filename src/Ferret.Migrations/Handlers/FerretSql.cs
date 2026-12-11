using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Engine.Reindex;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Handlers;

/// <summary>Renders Ferret migration operations to the SQL they execute.</summary>
internal static class FerretSql
{
    public static IReadOnlyList<SqlOperation> Render(MigrationOperation op, string ferretSchema) => op switch
    {
        EnsurePgTrgmExtensionOperation ext =>
            [Sql($"CREATE EXTENSION IF NOT EXISTS \"{Escape(ext.ExtensionName)}\";")],
        CreateSearchableIndexOperation create => [Sql(create.IndexSql, suppress: true)],
        DropSearchableIndexOperation drop =>
            [Sql($"DROP INDEX CONCURRENTLY IF EXISTS {Qualify(drop.Schema, drop.IndexName)};", suppress: true)],
        EnsureSidecarTableOperation sidecar => [Sql(
            sidecar.KeyParts.Count > 1
                ? FullTextDdlBuilder.CreateSidecarTable(
                    sidecar.SidecarTable, sidecar.SidecarSchema,
                    sidecar.SourceTable, sidecar.SourceSchema,
                    sidecar.KeyParts.Select(k => (k.ColumnName, k.ColumnType)).ToList())
                : FullTextDdlBuilder.CreateSidecarTable(
                    sidecar.SidecarTable, sidecar.SidecarSchema,
                    sidecar.SourceTable, sidecar.SourceSchema,
                    sidecar.IdColumn, sidecar.IdColumnType))],
        EnsureReindexJobsTableOperation => [Sql(FullTextDdlBuilder.EnsureReindexJobsTable(ferretSchema))],
        CreateFullTextGroupOperation c => CreateGroup(c, ferretSchema),
        AlterFullTextGroupOperation a => AlterGroup(a, ferretSchema),
        RecreateSyncTriggerOperation r => [Sql(SyncTrigger(r.SidecarTable, r.SidecarSchema, r.SourceTable, r.SourceSchema,
            r.KeyColumns, r.ColumnSuffix, r.AllGroups))],
        DropFullTextGroupOperation d => DropGroup(d),
        CreateJoinedTableTriggerOperation cj => CreateJoined(cj, ferretSchema),
        DropJoinedTableTriggerOperation dj => [Sql(DropJoined(dj))],
        DropSidecarTableOperation ds => DropSidecar(ds),
        EnsurePgvectorExtensionOperation => [Sql(VectorDdlBuilder.EnsureExtension())],
        EnsureVectorVersionRegistryOperation => [Sql(VectorDdlBuilder.CreateVersionRegistry(ferretSchema))],
        EnsureVectorSidecarTableOperation v => [Sql(VectorDdlBuilder.CreateSidecarTable(
            v.SidecarTable, v.SidecarSchema, v.SourceTable, v.SourceSchema, v.IdColumn, v.IdColumnType))],
        CreateVectorIndexOperation cv => CreateVector(cv),
        DropVectorIndexOperation dv => DropVector(dv),
        _ => throw new ArgumentOutOfRangeException(nameof(op), op.GetType().Name, "Not a Ferret migration operation."),
    };

    private static IReadOnlyList<SqlOperation> CreateJoined(CreateJoinedTableTriggerOperation op, string ferretSchema)
    {
        var functionName = FullTextSidecarNaming.ChangeTrackingFunctionName(op.SourceTable, op.JoinedTable, op.JoinedSchema);
        var triggerName = FullTextSidecarNaming.ChangeTrackingTriggerName(op.SourceTable, op.JoinedTable, op.JoinedSchema);
        return op.Sync == JoinSyncMode.Inline
            ?
            [
                Sql(FullTextDdlBuilder.CreateInlineJoinSyncFunctionAndTriggers(
                    op.JoinedTable, op.JoinedSchema,
                    op.SidecarTable, op.SidecarSchema,
                    op.SourceTable, op.SourceSchema,
                    ResolveKeyColumns(op.KeyColumns, op.IdColumn),
                    op.JoinPath, op.ColumnSuffix, op.AllGroups,
                    functionName, triggerName, functionSchema: op.SidecarSchema)),
            ]
            :
            [
                Sql(FullTextDdlBuilder.CreateChangeTrackingFunctionAndTrigger(
                    op.JoinedTable, op.JoinedSchema,
                    op.SourceTable, op.SourceSchema,
                    new[] { op.IdColumn },
                    op.JoinPath,
                    functionName,
                    triggerName,
                    ReindexJobIdentity.For(op.SourceSchema, op.SourceTable), op.GroupName,
                    functionSchema: op.SidecarSchema, ferretSchema)),
            ];
    }

    private static string DropJoined(DropJoinedTableTriggerOperation op)
    {
        var functionName = FullTextSidecarNaming.ChangeTrackingFunctionName(op.SourceTable, op.JoinedTable, op.JoinedSchema);
        var triggerName = FullTextSidecarNaming.ChangeTrackingTriggerName(op.SourceTable, op.JoinedTable, op.JoinedSchema);
        return op.Sync == JoinSyncMode.Inline
            ? FullTextDdlBuilder.DropInlineJoinSyncFunctionAndTriggers(
                op.JoinedTable, op.JoinedSchema, op.SidecarSchema, functionName, triggerName)
            : FullTextDdlBuilder.DropChangeTrackingFunctionAndTrigger(
                op.JoinedTable, op.JoinedSchema, op.SidecarSchema, functionName, triggerName);
    }

    private static List<SqlOperation> CreateGroup(CreateFullTextGroupOperation op, string ferretSchema)
    {
        var columnName = op.Group.Name + op.ColumnSuffix;
        var indexName = FullTextSidecarNaming.IndexName(op.SidecarTable, columnName);
        var keyColumns = ResolveKeyColumns(op.KeyColumns, op.IdColumn);
        var ops = new List<SqlOperation>
        {
            Sql(FullTextDdlBuilder.AddGroupColumn(op.SidecarTable, op.SidecarSchema, columnName)),
            Sql(FullTextDdlBuilder.CreateGroupIndex(op.SidecarTable, op.SidecarSchema, indexName, columnName)),
            Sql(SyncTrigger(op.SidecarTable, op.SidecarSchema, op.SourceTable, op.SourceSchema,
                keyColumns, op.ColumnSuffix, op.AllGroupsAfter)),
        };
        AddReindex(ops, op.ReindexMode, op.SidecarTable, op.SidecarSchema, op.SourceTable, op.SourceSchema,
            keyColumns, op.ColumnSuffix, op.AllGroupsAfter, op.Group.Name, op.ConcurrentBatchSize, ferretSchema);
        return ops;
    }

    private static List<SqlOperation> AlterGroup(AlterFullTextGroupOperation op, string ferretSchema)
    {
        var keyColumns = ResolveKeyColumns(op.KeyColumns, op.IdColumn);
        var ops = new List<SqlOperation>
        {
            Sql(SyncTrigger(op.SidecarTable, op.SidecarSchema, op.SourceTable, op.SourceSchema,
                keyColumns, op.ColumnSuffix, op.AllGroupsAfter)),
        };
        AddReindex(ops, op.ReindexMode, op.SidecarTable, op.SidecarSchema, op.SourceTable, op.SourceSchema,
            keyColumns, op.ColumnSuffix, op.AllGroupsAfter, op.Group.Name, op.ConcurrentBatchSize, ferretSchema);
        return ops;
    }

    private static List<SqlOperation> DropGroup(DropFullTextGroupOperation op)
    {
        var columnName = op.GroupName + op.ColumnSuffix;
        var indexName = FullTextSidecarNaming.IndexName(op.SidecarTable, columnName);
        return
        [
            Sql(FullTextDdlBuilder.DropGroupIndex(op.SidecarSchema, indexName)),
            Sql(FullTextDdlBuilder.DropGroupColumn(op.SidecarTable, op.SidecarSchema, columnName)),
            Sql(SyncTrigger(op.SidecarTable, op.SidecarSchema, op.SourceTable, op.SourceSchema,
                ResolveKeyColumns(op.KeyColumns, op.IdColumn), op.ColumnSuffix, op.AllGroupsAfter)),
        ];
    }

    private static List<SqlOperation> DropSidecar(DropSidecarTableOperation op)
    {
        var ops = new List<SqlOperation>();
        if (op.SourceTable is not null)
            ops.Add(Sql(FullTextDdlBuilder.DropSyncFunctionAndTrigger(
                op.SourceTable, op.SourceSchema, op.SidecarSchema,
                FullTextSidecarNaming.SyncFunctionName(op.SourceTable),
                FullTextSidecarNaming.SyncTriggerName(op.SourceTable))));
        ops.Add(Sql(FullTextDdlBuilder.DropSidecarTable(op.SidecarTable, op.SidecarSchema)));
        return ops;
    }

    private static List<SqlOperation> CreateVector(CreateVectorIndexOperation op)
    {
        var column = VectorSidecarNaming.ColumnName(op.Group.Name, op.ColumnSuffix, VectorSidecarNaming.CurrentVersion);
        // Vector backfill is explicit-only in v1 (call engine.ReindexAsync<T>); embeddings
        // require an out-of-process provider the queued worker does not carry, so no enqueue here.
        return
        [
            Sql(VectorDdlBuilder.AddGroupColumn(op.SidecarTable, op.SidecarSchema, column, op.Group.Dimensions)),
            Sql(VectorDdlBuilder.CreateGroupIndex(
                op.SidecarTable, op.SidecarSchema, VectorSidecarNaming.IndexName(op.SidecarTable, column),
                column, op.HnswM, op.HnswEfConstruction)),
        ];
    }

    private static List<SqlOperation> DropVector(DropVectorIndexOperation op)
    {
        var column = VectorSidecarNaming.ColumnName(op.Group.Name, op.ColumnSuffix, VectorSidecarNaming.CurrentVersion);
        return
        [
            Sql(VectorDdlBuilder.DropGroupIndex(op.SidecarSchema, VectorSidecarNaming.IndexName(op.SidecarTable, column))),
            Sql(VectorDdlBuilder.DropGroupColumn(op.SidecarTable, op.SidecarSchema, column)),
        ];
    }

    private static string SyncTrigger(
        string sidecarTable, string? sidecarSchema, string sourceTable, string? sourceSchema,
        IReadOnlyList<string> keyColumns, string columnSuffix, IReadOnlyList<FullTextGroup> allGroupsAfter) =>
        FullTextDdlBuilder.CreateSyncFunctionAndTrigger(
            sidecarTable, sidecarSchema, sourceTable, sourceSchema, keyColumns,
            FullTextSidecarNaming.SyncFunctionName(sourceTable),
            FullTextSidecarNaming.SyncTriggerName(sourceTable),
            columnSuffix, allGroupsAfter);

    private static void AddReindex(
        List<SqlOperation> ops, ReindexMode mode,
        string sidecarTable, string? sidecarSchema, string sourceTable, string? sourceSchema,
        IReadOnlyList<string> keyColumns, string columnSuffix, IReadOnlyList<FullTextGroup> allGroupsAfter,
        string groupName, int batchSize, string ferretSchema)
    {
        switch (mode)
        {
            case ReindexMode.Inline:
                ops.Add(Sql(FullTextDdlBuilder.Backfill(
                    sidecarTable, sidecarSchema, sourceTable, sourceSchema,
                    keyColumns, columnSuffix, allGroupsAfter)));
                break;
            case ReindexMode.Concurrent:
                ops.Add(Sql(FullTextDdlBuilder.EnqueueReindexJob(
                    ferretSchema, ReindexJobIdentity.For(sourceSchema, sourceTable), groupName, batchSize)));
                break;
        }
    }

    private static IReadOnlyList<string> ResolveKeyColumns(IReadOnlyList<string> keyColumns, string idColumn) =>
        keyColumns.Count > 0 ? keyColumns : new[] { idColumn };

    private static SqlOperation Sql(string sql, bool suppress = false) =>
        new() { Sql = sql, SuppressTransaction = suppress };

    private static string Qualify(string? schema, string name) =>
        schema is null ? $"\"{Escape(name)}\"" : $"\"{Escape(schema)}\".\"{Escape(name)}\"";

    private static string Escape(string identifier) => identifier.Replace("\"", "\"\"");
}
