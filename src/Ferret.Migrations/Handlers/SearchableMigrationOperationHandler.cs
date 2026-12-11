using System.Text.Json;
using Ferret.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Handlers;

internal sealed class SearchableMigrationOperationHandler
{
    public IReadOnlyList<MigrationOperation> GetOperations(
        IRelationalModel? source,
        IRelationalModel? target,
        IReadOnlyList<MigrationOperation> existingOperations)
    {
        var sourceIndices = ReadIndices(source);
        var targetIndices = ReadIndices(target);
        var operations = new List<MigrationOperation>();

        // Drops: source - target
        foreach (var (key, gone) in sourceIndices)
        {
            if (!targetIndices.ContainsKey(key))
            {
                operations.Add(new DropSearchableIndexOperation { IndexName = gone.IndexName, Schema = gone.Schema });
            }
        }

        // Creates and replacements
        foreach (var (key, def) in targetIndices)
        {
            if (!sourceIndices.TryGetValue(key, out var prev))
            {
                operations.Add(new CreateSearchableIndexOperation
                {
                    IndexName = def.IndexName,
                    TableName = def.TableName,
                    ColumnName = def.ColumnName,
                    IndexSql = def.IndexSql,
                });
                continue;
            }

            if (!string.Equals(prev.IndexSql, def.IndexSql, StringComparison.Ordinal))
            {
                operations.Add(new DropSearchableIndexOperation { IndexName = prev.IndexName, Schema = prev.Schema });
                operations.Add(new CreateSearchableIndexOperation
                {
                    IndexName = def.IndexName,
                    TableName = def.TableName,
                    ColumnName = def.ColumnName,
                    IndexSql = def.IndexSql,
                });
            }
        }

        // Extensions: emit one Ensure op per newly required extension when at least one
        // CreateSearchableIndexOperation is being added in this migration.
        if (operations.OfType<CreateSearchableIndexOperation>().Any())
        {
            var sourceExtensions = ReadExtensions(source);
            var targetExtensions = ReadExtensions(target);
            var newExtensions = targetExtensions.Except(sourceExtensions).ToList();
            var alreadyHandled = existingOperations.OfType<EnsurePgTrgmExtensionOperation>()
                .Select(o => o.ExtensionName)
                .Concat(operations.OfType<EnsurePgTrgmExtensionOperation>().Select(o => o.ExtensionName))
                .ToHashSet(StringComparer.Ordinal);

            for (var i = newExtensions.Count - 1; i >= 0; i--)
            {
                if (alreadyHandled.Contains(newExtensions[i])) continue;
                operations.Insert(0, new EnsurePgTrgmExtensionOperation { ExtensionName = newExtensions[i] });
            }
        }

        // Fulltext group diff
        var sourceGroups = ReadFullTextGroups(source);
        var targetGroups = ReadFullTextGroups(target);
        var ftOps = new List<MigrationOperation>();

        foreach (var (entityKey, sourceDto) in sourceGroups)
        {
            if (!targetGroups.ContainsKey(entityKey))
            {
                // Entity removed — drop its sync trigger/function and the whole side table
                ftOps.Add(new DropSidecarTableOperation
                {
                    SidecarTable = sourceDto.SidecarTable,
                    SidecarSchema = sourceDto.SidecarSchema,
                    SourceTable = sourceDto.SourceTable,
                    SourceSchema = sourceDto.SourceSchema,
                });
            }
        }

        foreach (var (entityKey, targetDto) in targetGroups)
        {
            var allGroupsAfter = targetDto.Groups.Select(g => g.ToDomain()).ToList();

            if (!sourceGroups.TryGetValue(entityKey, out var sourceDto))
            {
                // New entity — ensure sidecar table, then create each group
                ftOps.Add(new EnsureSidecarTableOperation
                {
                    SidecarTable = targetDto.SidecarTable,
                    SidecarSchema = targetDto.SidecarSchema,
                    SourceTable = targetDto.SourceTable,
                    SourceSchema = targetDto.SourceSchema,
                    IdColumn = targetDto.IdColumn,
                    IdColumnType = targetDto.IdColumnType,
                    KeyParts = targetDto.KeyParts
                        .Select(k => new EnsureSidecarTableOperation.KeyPart
                        {
                            ColumnName = k.ColumnName,
                            ColumnType = k.ColumnType,
                        })
                        .ToList(),
                });

                foreach (var g in targetDto.Groups)
                {
                    var group = g.ToDomain();
                    ftOps.Add(new CreateFullTextGroupOperation
                    {
                        Entity = entityKey,
                        SidecarTable = targetDto.SidecarTable,
                        SidecarSchema = targetDto.SidecarSchema,
                        SourceTable = targetDto.SourceTable,
                        SourceSchema = targetDto.SourceSchema,
                        IdColumn = targetDto.IdColumn,
                        KeyColumns = KeyColumnsOf(targetDto),
                        ColumnSuffix = targetDto.ColumnSuffix,
                        Group = group,
                        AllGroupsAfter = allGroupsAfter,
                        ReindexMode = g.Reindex,
                    });
                }
            }
            else
            {
                // Both have it — diff by group name
                var groupOpsBefore = ftOps.Count;
                var sourceByName = sourceDto.Groups.ToDictionary(g => g.Name, StringComparer.Ordinal);
                var targetByName = targetDto.Groups.ToDictionary(g => g.Name, StringComparer.Ordinal);

                foreach (var (groupName, sourceGroup) in sourceByName)
                {
                    if (!targetByName.ContainsKey(groupName))
                    {
                        ftOps.Add(new DropFullTextGroupOperation
                        {
                            SidecarTable = targetDto.SidecarTable,
                            SidecarSchema = targetDto.SidecarSchema,
                            SourceTable = targetDto.SourceTable,
                            SourceSchema = targetDto.SourceSchema,
                            IdColumn = targetDto.IdColumn,
                            KeyColumns = KeyColumnsOf(targetDto),
                            ColumnSuffix = targetDto.ColumnSuffix,
                            GroupName = groupName,
                            AllGroupsAfter = allGroupsAfter,
                        });
                    }
                }

                foreach (var (groupName, targetGroup) in targetByName)
                {
                    if (!sourceByName.TryGetValue(groupName, out var prevGroup))
                    {
                        var group = targetGroup.ToDomain();
                        ftOps.Add(new CreateFullTextGroupOperation
                        {
                            Entity = entityKey,
                            SidecarTable = targetDto.SidecarTable,
                            SidecarSchema = targetDto.SidecarSchema,
                            SourceTable = targetDto.SourceTable,
                            SourceSchema = targetDto.SourceSchema,
                            IdColumn = targetDto.IdColumn,
                            KeyColumns = KeyColumnsOf(targetDto),
                            ColumnSuffix = targetDto.ColumnSuffix,
                            Group = group,
                            AllGroupsAfter = allGroupsAfter,
                            ReindexMode = targetGroup.Reindex,
                        });
                    }
                    else if (!GroupsEqual(prevGroup, targetGroup))
                    {
                        var group = targetGroup.ToDomain();
                        ftOps.Add(new AlterFullTextGroupOperation
                        {
                            Entity = entityKey,
                            SidecarTable = targetDto.SidecarTable,
                            SidecarSchema = targetDto.SidecarSchema,
                            SourceTable = targetDto.SourceTable,
                            SourceSchema = targetDto.SourceSchema,
                            IdColumn = targetDto.IdColumn,
                            KeyColumns = KeyColumnsOf(targetDto),
                            ColumnSuffix = targetDto.ColumnSuffix,
                            Group = group,
                            AllGroupsAfter = allGroupsAfter,
                            ReindexMode = targetGroup.Reindex,
                        });
                    }
                }

                // A database migrated by an older Ferret holds an older owner trigger body. Only
                // entities with a [SearchJoin] group have a body that changed; a group op above
                // already re-emits the trigger.
                if (sourceDto.SyncRevision < targetDto.SyncRevision
                    && targetDto.Groups.Any(g => g.Properties.Any(p => p.Join is not null))
                    && ftOps.Count == groupOpsBefore)
                {
                    ftOps.Add(new RecreateSyncTriggerOperation
                    {
                        SidecarTable = targetDto.SidecarTable,
                        SidecarSchema = targetDto.SidecarSchema,
                        SourceTable = targetDto.SourceTable,
                        SourceSchema = targetDto.SourceSchema,
                        KeyColumns = KeyColumnsOf(targetDto),
                        ColumnSuffix = targetDto.ColumnSuffix,
                        AllGroups = allGroupsAfter,
                    });
                }
            }
        }

        // Joined-table trigger diff: per entity, compute the set of joined tables referenced by
        // any property's JoinPath and emit create/drop trigger ops for added/removed tables. A
        // table whose sync mode flips is dropped (old mode) then created (new mode). An inline
        // trigger embeds every group's tsvector SQL, so any change to the entity rebuilds it.
        foreach (var entityKey in sourceGroups.Keys.Union(targetGroups.Keys, StringComparer.Ordinal))
        {
            sourceGroups.TryGetValue(entityKey, out var sourceDto);
            targetGroups.TryGetValue(entityKey, out var targetDto);

            var sourceTables = JoinedTables(sourceDto);
            var targetTables = JoinedTables(targetDto);
            var owner = targetDto ?? sourceDto;
            if (owner is null) continue;
            // SyncRevision versions the owner trigger only; it does not rebuild joined triggers.
            var entityChanged = sourceDto is null || targetDto is null ||
                !string.Equals(JsonSerializer.Serialize(sourceDto with { SyncRevision = 0 }),
                    JsonSerializer.Serialize(targetDto with { SyncRevision = 0 }), StringComparison.Ordinal);

            bool Rebuild(JoinedTable before, JoinedTable after) =>
                before.Sync != after.Sync || (after.Sync == JoinSyncMode.Inline && entityChanged);

            foreach (var (table, entry) in sourceTables)
            {
                if (targetTables.TryGetValue(table, out var next) && !Rebuild(entry, next)) continue;
                ftOps.Add(new DropJoinedTableTriggerOperation
                {
                    Entity = entityKey,
                    SidecarTable = owner.SidecarTable,
                    SidecarSchema = owner.SidecarSchema,
                    SourceTable = owner.SourceTable,
                    SourceSchema = owner.SourceSchema,
                    IdColumn = owner.IdColumn,
                    JoinedTable = entry.Table,
                    JoinedSchema = entry.Schema,
                    Sync = entry.Sync,
                });
            }

            foreach (var (table, entry) in targetTables)
            {
                if (sourceTables.TryGetValue(table, out var prev) && !Rebuild(prev, entry)) continue;
                ftOps.Add(new CreateJoinedTableTriggerOperation
                {
                    Entity = entityKey,
                    SidecarTable = owner.SidecarTable,
                    SidecarSchema = owner.SidecarSchema,
                    SourceTable = owner.SourceTable,
                    SourceSchema = owner.SourceSchema,
                    IdColumn = owner.IdColumn,
                    JoinedTable = entry.Table,
                    JoinedSchema = entry.Schema,
                    GroupName = entry.GroupName,
                    JoinPath = entry.JoinPath,
                    Sync = entry.Sync,
                    KeyColumns = KeyColumnsOf(owner),
                    ColumnSuffix = owner.ColumnSuffix,
                    AllGroups = owner.Groups.Select(g => g.ToDomain()).ToList(),
                });
            }
        }

        if (ftOps.Count > 0)
        {
            var needsJobsTable = ftOps.Any(op =>
                op is CreateFullTextGroupOperation c && c.ReindexMode != ReindexMode.Inline ||
                op is AlterFullTextGroupOperation a && a.ReindexMode != ReindexMode.Inline ||
                // A joined-table trigger's body INSERTs into ferret_reindex_jobs, so the
                // table must exist regardless of the group's reindex mode (Inline included).
                // An inline-synced join's triggers refresh the sidecar directly instead.
                op is CreateJoinedTableTriggerOperation { Sync: JoinSyncMode.Queued });

            if (needsJobsTable)
            {
                ftOps.Insert(0, new EnsureReindexJobsTableOperation());
            }

            operations.AddRange(ftOps);
        }

        return operations;
    }

    private sealed record JoinedTable(string Table, string? Schema, JoinPath JoinPath, string GroupName, JoinSyncMode Sync);

    private static IReadOnlyDictionary<string, JoinedTable> JoinedTables(FullTextEntityGroupsDto? dto)
    {
        var result = new Dictionary<string, JoinedTable>(StringComparer.Ordinal);
        if (dto is null) return result;

        foreach (var group in dto.Groups)
        {
            foreach (var property in group.Properties)
            {
                if (property.Join is null) continue;
                var hops = property.Join.Hops;
                for (var i = 0; i < hops.Count; i++)
                {
                    var hop = hops[i];
                    var key = hop.Schema is null ? hop.TableName : $"{hop.Schema}.{hop.TableName}";
                    var subPath = new JoinPath
                    {
                        Hops = hops.Take(i + 1).Select(h => h.ToDomain()).ToList(),
                    };
                    result[key] = new JoinedTable(hop.TableName, hop.Schema, subPath, group.Name, hop.Sync);
                }
            }
        }
        return result;
    }

    private static IReadOnlyList<string> KeyColumnsOf(FullTextEntityGroupsDto dto) =>
        dto.KeyParts.Count > 0
            ? dto.KeyParts.Select(k => k.ColumnName).ToList()
            : new List<string> { dto.IdColumn };

    private static bool GroupsEqual(FullTextGroupDto a, FullTextGroupDto b) =>
        string.Equals(
            JsonSerializer.Serialize(a),
            JsonSerializer.Serialize(b),
            StringComparison.Ordinal);

    private static IReadOnlyDictionary<string, FullTextEntityGroupsDto> ReadFullTextGroups(IRelationalModel? model)
    {
        var result = new Dictionary<string, FullTextEntityGroupsDto>(StringComparer.Ordinal);
        if (model is null) return result;

        foreach (var entityType in model.Model.GetEntityTypes())
        {
            var annotation = entityType.FindAnnotation(SearchableAnnotationKeys.FullTextGroupsV1);
            if (annotation?.Value is not string json) continue;
            var dto = JsonSerializer.Deserialize<FullTextEntityGroupsDto>(json);
            if (dto is null) continue;
            // Keyed by source table, like EF matches tables: renaming or moving the CLR class keeps the side table.
            result[FerretMigrationKeys.Table(dto.SourceSchema, model.Model.GetDefaultSchema(), dto.SourceTable)] = dto;
        }
        return result;
    }

    private static IReadOnlyDictionary<string, SearchIndexDefinition> ReadIndices(IRelationalModel? model)
    {
        var result = new Dictionary<string, SearchIndexDefinition>(StringComparer.Ordinal);
        if (model is null) return result;

        foreach (var entityType in model.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                var annotation = property.FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1);
                if (annotation?.Value is not string json) continue;
                var def = JsonSerializer.Deserialize<SearchIndexDefinition>(json);
                if (def is null) continue;
                // Index names carry no schema: the same table in two schemas must not collide.
                result[FerretMigrationKeys.Table(def.Schema, model.Model.GetDefaultSchema(), def.IndexName)] = def;
            }
        }
        return result;
    }

    private static IReadOnlySet<string> ReadExtensions(IRelationalModel? model)
    {
        if (model is null) return new HashSet<string>(StringComparer.Ordinal);
        var annotation = model.Model.FindAnnotation(SearchableAnnotationKeys.RequiredExtensionsV1);
        if (annotation?.Value is not string json) return new HashSet<string>(StringComparer.Ordinal);
        var arr = JsonSerializer.Deserialize<string[]>(json) ?? [];
        return arr.ToHashSet(StringComparer.Ordinal);
    }
}
