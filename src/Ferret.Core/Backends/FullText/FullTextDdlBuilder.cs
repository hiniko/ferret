using System.Text;

namespace Ferret.Core.Backends.FullText;

public static class FullTextDdlBuilder
{
    public static string CreateSidecarTable(
        string sidecarTable,
        string? sidecarSchema,
        string sourceTable,
        string? sourceSchema,
        string idColumn,
        string idColumnType) =>
        CreateSidecarTable(sidecarTable, sidecarSchema, sourceTable, sourceSchema,
            new[] { (idColumn, idColumnType) });

    public static string CreateSidecarTable(
        string sidecarTable,
        string? sidecarSchema,
        string sourceTable,
        string? sourceSchema,
        IReadOnlyList<(string Column, string Type)> keyParts)
    {
        var sidecar = Qualify(sidecarSchema, sidecarTable);
        var source  = Qualify(sourceSchema,  sourceTable);
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE IF NOT EXISTS ").Append(sidecar).AppendLine(" (");

        if (keyParts.Count == 1)
        {
            var (col, type) = keyParts[0];
            sb.Append("    \"").Append(Escape(col)).Append("\" ").Append(type)
              .Append(" PRIMARY KEY REFERENCES ").Append(source)
              .Append(" (\"").Append(Escape(col)).AppendLine("\") ON DELETE CASCADE,");
        }
        else
        {
            foreach (var (col, type) in keyParts)
                sb.Append("    \"").Append(Escape(col)).Append("\" ").Append(type).AppendLine(" NOT NULL,");

            var cols = string.Join(", ", keyParts.Select(k => $"\"{Escape(k.Column)}\""));
            sb.Append("    PRIMARY KEY (").Append(cols).AppendLine("),");
            sb.Append("    FOREIGN KEY (").Append(cols).Append(") REFERENCES ").Append(source)
              .Append(" (").Append(cols).AppendLine(") ON DELETE CASCADE,");
        }

        sb.AppendLine("    \"updated_at\" timestamptz NOT NULL DEFAULT now()");
        sb.AppendLine(");");
        return sb.ToString();
    }

    public static string AddGroupColumn(string sidecarTable, string? sidecarSchema, string groupColumn) =>
        $"ALTER TABLE {Qualify(sidecarSchema, sidecarTable)} ADD COLUMN IF NOT EXISTS \"{Escape(groupColumn)}\" tsvector;\n";

    public static string CreateGroupIndex(string sidecarTable, string? sidecarSchema, string indexName, string groupColumn) =>
        $"CREATE INDEX IF NOT EXISTS \"{Escape(indexName)}\" ON {Qualify(sidecarSchema, sidecarTable)} USING gin (\"{Escape(groupColumn)}\");\n";

    public static string DropGroupIndex(string? sidecarSchema, string indexName) =>
        $"DROP INDEX IF EXISTS {Qualify(sidecarSchema, indexName)};\n";

    public static string DropGroupColumn(string sidecarTable, string? sidecarSchema, string groupColumn) =>
        $"ALTER TABLE {Qualify(sidecarSchema, sidecarTable)} DROP COLUMN IF EXISTS \"{Escape(groupColumn)}\";\n";

    public static string CreateSyncFunctionAndTrigger(
        string sidecarTable,
        string? sidecarSchema,
        string sourceTable,
        string? sourceSchema,
        string idColumn,
        string functionName,
        string triggerName,
        string columnSuffix,
        IReadOnlyList<FullTextGroup> groups) =>
        CreateSyncFunctionAndTrigger(sidecarTable, sidecarSchema, sourceTable, sourceSchema,
            new[] { idColumn }, functionName, triggerName, columnSuffix, groups);

    public static string CreateSyncFunctionAndTrigger(
        string sidecarTable,
        string? sidecarSchema,
        string sourceTable,
        string? sourceSchema,
        IReadOnlyList<string> keyColumns,
        string functionName,
        string triggerName,
        string columnSuffix,
        IReadOnlyList<FullTextGroup> groups)
    {
        if (groups.Count == 0)
        {
            return DropSyncFunctionAndTrigger(sourceTable, sourceSchema, sidecarSchema, functionName, triggerName);
        }

        var sidecar = Qualify(sidecarSchema, sidecarTable);
        var source  = Qualify(sourceSchema,  sourceTable);
        var function = Qualify(sidecarSchema, functionName);
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));

        // A group of owner-local properties only is upserted from NEW.* values. A group
        // with a [SearchJoin] is recomputed in full with the per-owner refresh, so an owner
        // edit keeps its joined text and an owner-side FK change picks up the newly
        // referenced row. Queued joins need no row lock here: a child write racing this
        // owner write enqueues a reindex job, and the worker's later recompute heals the row.
        var groupColumns = groups
            .Where(g => !HasJoin(g))
            .Select(g => (
                Group: g,
                Column: Escape(g.Name + columnSuffix),
                LocalProps: g.Properties.Where(p => p.Join is null).ToList()))
            .Where(g => g.LocalProps.Count > 0)
            .ToList();

        var joinedGroups = groups
            .Where(HasJoin)
            .Select(g => (Group: g, OwnerColumns: OwnerColumnsRead(g)))
            .Where(g => g.OwnerColumns.Count > 0)
            .ToList();

        if (groupColumns.Count == 0 && joinedGroups.Count == 0)
        {
            return DropSyncFunctionAndTrigger(sourceTable, sourceSchema, sidecarSchema, functionName, triggerName);
        }

        // Collect all distinct owner source columns the trigger depends on, sorted deterministically
        var allColumns = groupColumns
            .SelectMany(g => g.LocalProps.Select(p => p.ColumnName))
            .Concat(joinedGroups.SelectMany(g => g.OwnerColumns))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();

        // ── Function ──────────────────────────────────────────────────────────
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $$");
        sb.AppendLine("BEGIN");

        if (groupColumns.Count > 0)
            AppendLocalUpsert(sb, sidecar, keyList, escapedKeys, groupColumns);

        if (joinedGroups.Count > 0)
        {
            // The FK check only takes KEY SHARE on an inline N:1 row, which does not wait for a
            // concurrent UPDATE of it; that UPDATE's own trigger cannot see this uncommitted
            // owner. FOR SHARE waits for it, and the refresh (a later statement, so a fresh
            // snapshot under READ COMMITTED) then reads its committed text.
            foreach (var hop in joinedGroups
                         .SelectMany(g => g.Group.Properties)
                         .Select(p => p.Join?.Hops[0])
                         .OfType<Ferret.Abstractions.Search.JoinHop>()
                         .Where(h => h.ForeignKeyOwningSide && h.Sync == JoinSyncMode.Inline)
                         .Select(h => (Table: Qualify(h.Schema, h.TableName), Ref: Escape(h.ReferencedKeyColumn), Fk: Escape(h.ForeignKeyColumn)))
                         .Distinct()
                         .OrderBy(h => h.Table, StringComparer.Ordinal))
            {
                sb.AppendLine($"    PERFORM 1 FROM {hop.Table} WHERE \"{hop.Ref}\" = NEW.\"{hop.Fk}\" FOR SHARE;");
            }

            var composed = ComposeGroups(joinedGroups.Select(g => g.Group).ToList(), sourceTable, sourceSchema, keyColumns);
            var where = "WHERE " + string.Join(" AND ", escapedKeys.Select(k => $"{OwnerKeyRef(composed, k)} = NEW.\"{k}\""));
            AppendOwnerRefresh(sb, sidecar, source, keyColumns, columnSuffix, composed, where);
            sb.AppendLine(";");
        }

        sb.AppendLine("    RETURN NEW;");
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        // ── Trigger ───────────────────────────────────────────────────────────
        var updateOfCols = string.Join(", ", allColumns.Select(c => $"\"{Escape(c)}\""));
        sb.AppendLine($"CREATE OR REPLACE TRIGGER \"{Escape(triggerName)}\"");
        sb.AppendLine($"AFTER INSERT OR UPDATE OF {updateOfCols}");
        sb.AppendLine($"ON {source}");
        sb.AppendLine("FOR EACH ROW EXECUTE FUNCTION");
        sb.AppendLine($"{function}();");

        return sb.ToString();
    }

    private static bool HasJoin(FullTextGroup group) =>
        group.Properties.Any(p => p.Join is not null);

    // Owner columns the composed per-owner SQL reads: owner-local properties and the FK
    // columns of N:1 first hops.
    private static List<string> OwnerColumnsRead(FullTextGroup group) =>
        group.Properties
            .Select(p => p.Join is null ? p.ColumnName
                : p.Join.Hops[0].ForeignKeyOwningSide ? p.Join.Hops[0].ForeignKeyColumn
                : null)
            .OfType<string>()
            .ToList();

    private static void AppendLocalUpsert(
        StringBuilder sb, string sidecar, string keyList, IReadOnlyList<string> escapedKeys,
        IReadOnlyList<(FullTextGroup Group, string Column, List<FullTextGroupProperty> LocalProps)> groupColumns)
    {
        // INSERT INTO sidecar (...) VALUES (...) ON CONFLICT DO UPDATE SET ...
        sb.Append($"    INSERT INTO {sidecar} (").Append(keyList);
        foreach (var (_, col, _) in groupColumns)
            sb.Append($", \"{col}\"");
        sb.AppendLine(", \"updated_at\")");

        sb.Append("    VALUES (")
          .Append(string.Join(", ", escapedKeys.Select(k => $"NEW.\"{k}\"")));
        foreach (var (group, _, localProps) in groupColumns)
            sb.Append(", ").Append(BuildGroupExpression(group, localProps));
        sb.AppendLine(", now())");

        sb.Append("    ON CONFLICT (").Append(keyList).AppendLine(") DO UPDATE SET");
        for (var i = 0; i < groupColumns.Count; i++)
        {
            var col = groupColumns[i].Column;
            sb.Append($"        \"{col}\" = EXCLUDED.\"{col}\"");
            sb.AppendLine(",");
        }
        sb.AppendLine("        \"updated_at\" = now();");
    }

    public static string DropSyncFunctionAndTrigger(
        string sourceTable,
        string? sourceSchema,
        string? functionSchema,
        string functionName,
        string triggerName)
    {
        var source = Qualify(sourceSchema, sourceTable);
        return $"DROP TRIGGER IF EXISTS \"{Escape(triggerName)}\" ON {source};\n" +
               $"DROP FUNCTION IF EXISTS {Qualify(functionSchema, functionName)}();\n";
    }

    public static string Backfill(
        string sidecarTable, string? sidecarSchema,
        string sourceTable,  string? sourceSchema,
        string idColumn, string columnSuffix,
        IReadOnlyList<FullTextGroup> groups) =>
        Backfill(sidecarTable, sidecarSchema, sourceTable, sourceSchema,
            new[] { idColumn }, columnSuffix, groups);

    public static string Backfill(
        string sidecarTable, string? sidecarSchema,
        string sourceTable,  string? sourceSchema,
        IReadOnlyList<string> keyColumns, string columnSuffix,
        IReadOnlyList<FullTextGroup> groups)
    {
        var sidecar = Qualify(sidecarSchema, sidecarTable);
        var source  = Qualify(sourceSchema,  sourceTable);
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var columns = groups.Select(g => g.Name + columnSuffix).ToList();
        var composed = ComposeGroups(groups, sourceTable, sourceSchema, keyColumns);

        var sb = new StringBuilder();
        sb.Append("INSERT INTO ").Append(sidecar).Append(" (").Append(keyColumnList).Append(", ");
        sb.Append(string.Join(", ", columns.Select(c => $"\"{Escape(c)}\""))).AppendLine(", \"updated_at\")");
        sb.Append("SELECT ").Append(SelectKeyColumns(composed, keyColumns, escapedKeys)).Append(", ");
        sb.Append(string.Join(", ", composed.Sources.Select(g => BuildGroupSelectExpression(g, composed.HasJoins))));
        sb.AppendLine(", now()");
        sb.Append("FROM ").Append(source);
        AppendComposedTail(sb, composed, keyColumns);
        sb.AppendLine();
        sb.Append("ON CONFLICT (").Append(keyColumnList).AppendLine(") DO UPDATE SET");
        foreach (var col in columns)
        {
            sb.Append("    \"").Append(Escape(col)).Append("\" = EXCLUDED.\"").Append(Escape(col)).AppendLine("\",");
        }
        sb.AppendLine("    \"updated_at\" = now();");
        return sb.ToString();
    }

#pragma warning disable RS0027 // single-key overload keeps greaterThan defaulted for source-compat
    public static string BackfillBatch(
        string sidecarTable, string? sidecarSchema,
        string sourceTable,  string? sourceSchema,
        string idColumn, string columnSuffix,
        IReadOnlyList<FullTextGroup> groups,
        bool greaterThan = true) =>
        BackfillBatch(sidecarTable, sidecarSchema, sourceTable, sourceSchema,
            new[] { idColumn }, columnSuffix, groups, greaterThan);
#pragma warning restore RS0027

    public static string BackfillBatch(
        string sidecarTable, string? sidecarSchema,
        string sourceTable,  string? sourceSchema,
        IReadOnlyList<string> keyColumns, string columnSuffix,
        IReadOnlyList<FullTextGroup> groups,
        bool greaterThan)
    {
        var sidecar = Qualify(sidecarSchema, sidecarTable);
        var source  = Qualify(sourceSchema,  sourceTable);
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var composed = ComposeGroups(groups, sourceTable, sourceSchema, keyColumns);

        var sb = new StringBuilder();
        sb.Append("WITH \"_batch\" AS (").AppendLine();
        AppendBatchKeys(sb, source, escapedKeys, greaterThan);
        sb.AppendLine("), \"_indexed\" AS (");
        var whereKeyList = string.Join(", ", escapedKeys.Select(k => OwnerKeyRef(composed, k)));
        var where = escapedKeys.Count == 1
            ? $"WHERE {whereKeyList} IN (SELECT \"{escapedKeys[0]}\" FROM \"_batch\")"
            : $"WHERE ({whereKeyList}) IN (SELECT {keyColumnList} FROM \"_batch\")";
        AppendOwnerRefresh(sb, sidecar, source, keyColumns, columnSuffix, composed, where);
        sb.AppendLine();
        sb.Append("RETURNING ").Append(keyColumnList).AppendLine();
        sb.AppendLine(")");
        if (escapedKeys.Count == 1)
        {
            // ORDER BY ... LIMIT 1 instead of max(): max() has no aggregate for
            // some key types (e.g. uuid) but every key type is orderable.
            var k = escapedKeys[0];
            sb.Append("SELECT count(*), (SELECT \"").Append(k)
              .Append("\" FROM \"_indexed\" ORDER BY \"").Append(k).Append("\" DESC LIMIT 1) FROM \"_indexed\";");
        }
        else
        {
            var orderDesc = string.Join(", ", escapedKeys.Select(k => $"\"{k}\" DESC"));
            sb.Append("SELECT count(*), ")
              .Append(string.Join(", ", escapedKeys.Select(k =>
                  $"(SELECT \"{k}\" FROM \"_indexed\" ORDER BY {orderDesc} LIMIT 1)")))
              .Append(" FROM \"_indexed\";");
        }
        return sb.ToString();
    }

    // The reindex worker runs each batch as two statements in one READ COMMITTED transaction:
    // LockBatch, then RefreshLockedOwners. The refresh reads with its statement's snapshot, so
    // without a lock a concurrent owner edit that commits while the refresh waits on its sidecar
    // row is overwritten with the text read before it.
    //
    // LockBatch locks the batch's owner rows FOR SHARE SKIP LOCKED, in key order, so the worker
    // never waits on an owner row (it cannot deadlock with, or queue behind, a transaction that
    // holds one). A skipped owner is being written: it is re-enqueued as a targeted job, as the
    // joined-table triggers enqueue owners, and its own sync trigger also refreshes it on
    // commit.
    //
    // With no jobs table (jobsTable null: an Inline-only setup reindexed with
    // engine.ReindexAsync) there is nowhere to re-enqueue a skipped owner, so the batch locks
    // FOR SHARE and waits for a held owner instead. Its refresh then reads that owner's committed
    // text; the cost is that it can deadlock with, or queue behind, an app transaction.
    //
    // Returns one row: the batch's row count, its max key (one column per key part) and
    // the locked keys as a JSON array of objects, NULL when none were locked. Binds @last_id
    // (or @last_id0..n) and @batch_size.
    internal static string LockBatch(
        string sourceTable, string? sourceSchema,
        IReadOnlyList<string> keyColumns,
        bool greaterThan,
        string? jobsTable, string entityName, string groupName)
    {
        var source = Qualify(sourceSchema, sourceTable);
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));

        var sb = new StringBuilder();
        sb.AppendLine("WITH \"_batch\" AS (");
        AppendBatchKeys(sb, source, escapedKeys, greaterThan);
        sb.AppendLine("), \"_locked\" AS (");
        sb.Append("    SELECT ").Append(keyColumnList).Append(" FROM ").AppendLine(source);
        sb.Append("    WHERE (").Append(keyColumnList).Append(") IN (SELECT ").Append(keyColumnList).AppendLine(" FROM \"_batch\")");
        sb.Append("    ORDER BY ").Append(keyColumnList).AppendLine();
        if (jobsTable is null)
        {
            sb.AppendLine("    FOR SHARE");
        }
        else
        {
            sb.AppendLine("    FOR SHARE SKIP LOCKED");
            AppendRequeueSkipped(sb, jobsTable, entityName, groupName, escapedKeys);
        }
        sb.AppendLine(")");
        var orderDesc = string.Join(", ", escapedKeys.Select(k => $"\"{k}\" DESC"));
        var lockedJson = "json_build_object(" +
            string.Join(", ", keyColumns.Select((k, i) => $"'{k.Replace("'", "''")}', \"{escapedKeys[i]}\"")) + ")";
        sb.Append("SELECT (SELECT count(*) FROM \"_batch\"), ");
        foreach (var k in escapedKeys)
            sb.Append($"(SELECT \"{k}\" FROM \"_batch\" ORDER BY {orderDesc} LIMIT 1), ");
        sb.Append($"(SELECT json_agg({lockedJson}) FROM \"_locked\");");
        return sb.ToString();
    }

    // Inserts a pending targeted job for each owner in "_batch" that "_locked" skipped.
    private static void AppendRequeueSkipped(
        StringBuilder sb, string jobsTable, string entityName, string groupName, IReadOnlyList<string> escapedKeys)
    {
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var batchKeys = string.Join(", ", escapedKeys.Select(k => $"\"b\".\"{k}\""));
        var keyText = OwnerKeyText(escapedKeys.Select(k => $"\"b\".\"{k}\"").ToList());
        var entityLit = entityName.Replace("'", "''");
        var groupLit  = groupName.Replace("'", "''");

        sb.AppendLine("), \"_requeued\" AS (");
        sb.AppendLine($"    INSERT INTO {jobsTable} (\"entity\", \"group_name\", \"status\", \"batch_size\", \"last_id\")");
        sb.AppendLine($"    SELECT '{entityLit}', '{groupLit}', 'pending', 0, {keyText}");
        sb.AppendLine("    FROM \"_batch\" \"b\"");
        sb.Append("    WHERE (").Append(batchKeys).Append(") NOT IN (SELECT ").Append(keyColumnList).AppendLine(" FROM \"_locked\")");
        sb.AppendLine("      AND NOT EXISTS (");
        sb.AppendLine($"          SELECT 1 FROM {jobsTable}");
        sb.AppendLine($"          WHERE \"entity\" = '{entityLit}' AND \"group_name\" = '{groupLit}'");
        sb.AppendLine($"            AND \"status\" = 'pending' AND \"last_id\" = {keyText})");
    }

    // The per-owner refresh for the owners LockBatch locked, bound as @owners (its JSON). A
    // separate statement, so under READ COMMITTED it reads with a snapshot taken after the locks.
    // keyTypes are the key columns' SQL types (format_type), in keyColumns order: the JSON is
    // read back with json_to_recordset over the key columns only, since populating the owner's
    // whole row type would run every other column's input with NULL and fail on a NOT NULL domain.
    internal static string RefreshLockedOwners(
        string sidecarTable, string? sidecarSchema,
        string sourceTable,  string? sourceSchema,
        IReadOnlyList<string> keyColumns, IReadOnlyList<string> keyTypes, string columnSuffix,
        IReadOnlyList<FullTextGroup> groups)
    {
        var source = Qualify(sourceSchema, sourceTable);
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var composed = ComposeGroups(groups, sourceTable, sourceSchema, keyColumns);
        var where = $"WHERE ({string.Join(", ", escapedKeys.Select(k => OwnerKeyRef(composed, k)))}) IN " +
                    $"(SELECT {keyColumnList} FROM json_to_recordset(@owners::json) AS \"_owners\"(" +
                    string.Join(", ", escapedKeys.Select((k, i) => $"\"{k}\" {keyTypes[i]}")) + "))";

        var sb = new StringBuilder();
        AppendOwnerRefresh(sb, Qualify(sidecarSchema, sidecarTable), source, keyColumns, columnSuffix, composed, where);
        sb.Append(';');
        return sb.ToString();
    }

    // The jobs table's text form of an owner key: the key's text for one column; for a composite
    // key each part escaped ('\' -> '\\', '|' -> '\|') and '|'-joined, byte-identical to
    // ReindexJobProcessor.EncodeCompositeKey.
    private static string OwnerKeyText(IReadOnlyList<string> parts) =>
        parts.Count == 1
            ? $"{parts[0]}::text"
            : "concat_ws('|', " + string.Join(", ", parts.Select(p =>
                $"replace(replace({p}::text, '\\', '\\\\'), '|', '\\|')")) + ")";

    // The keys of one batch: the next @batch_size owners after (or from) the @last_id cursor.
    private static void AppendBatchKeys(StringBuilder sb, string source, IReadOnlyList<string> escapedKeys, bool greaterThan)
    {
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var op = greaterThan ? ">" : ">=";
        sb.Append("    SELECT ").Append(keyColumnList).AppendLine();
        sb.Append("    FROM ").Append(source).AppendLine();
        if (escapedKeys.Count == 1)
        {
            sb.Append("    WHERE \"").Append(escapedKeys[0]).Append("\" ").Append(op).AppendLine(" @last_id");
        }
        else
        {
            sb.Append("    WHERE (").Append(keyColumnList).Append(") ").Append(op)
              .Append(" (").Append(string.Join(", ", escapedKeys.Select((_, i) => $"@last_id{i}"))).AppendLine(")");
        }
        sb.Append("    ORDER BY ").Append(keyColumnList).AppendLine();
        sb.AppendLine("    LIMIT @batch_size");
    }

    // The per-owner refresh: recompute every composed group for the owners matched by
    // whereClause and upsert their sidecar rows. The reindex job (BackfillBatch), the owner sync
    // trigger and inline joined-table triggers all emit this one statement, so the tsvector
    // expression cannot drift between them. Ends without a terminator.
    private static void AppendOwnerRefresh(
        StringBuilder sb, string sidecar, string source,
        IReadOnlyList<string> keyColumns, string columnSuffix,
        ComposedGroups composed, string whereClause)
    {
        var escapedKeys = keyColumns.Select(Escape).ToList();
        var keyColumnList = string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));
        var columns = composed.Sources.Select(g => g.Group.Name + columnSuffix).ToList();

        sb.Append("INSERT INTO ").Append(sidecar).Append(" (").Append(keyColumnList).Append(", ");
        sb.Append(string.Join(", ", columns.Select(c => $"\"{Escape(c)}\""))).AppendLine(", \"updated_at\")");
        sb.Append("SELECT ").Append(SelectKeyColumns(composed, keyColumns, escapedKeys)).Append(", ");
        sb.Append(string.Join(", ", composed.Sources.Select(g => BuildGroupSelectExpression(g, composed.HasJoins))));
        sb.AppendLine(", now()");
        sb.Append("FROM ").Append(source);
        AppendJoins(sb, composed);
        sb.AppendLine();
        sb.AppendLine(whereClause);
        AppendGroupBy(sb, composed, keyColumns);
        sb.Append("ON CONFLICT (").Append(keyColumnList).AppendLine(") DO UPDATE SET");
        foreach (var col in columns)
        {
            sb.Append("    \"").Append(Escape(col)).Append("\" = EXCLUDED.\"").Append(Escape(col)).AppendLine("\",");
        }
        sb.Append("    \"updated_at\" = now()");
    }

    private static string OwnerKeyRef(ComposedGroups composed, string escapedColumn) =>
        composed.HasJoins ? OwnerQualify(escapedColumn) : $"\"{escapedColumn}\"";

    private sealed record ComposedGroup(FullTextGroup Group, ComposedTextSource Source);

    private sealed record ComposedGroups(
        IReadOnlyList<ComposedGroup> Sources,
        IReadOnlyList<ComposedJoin> Joins,
        bool HasJoins);

    private static ComposedGroups ComposeGroups(
        IReadOnlyList<FullTextGroup> groups,
        string ownerTable,
        string? ownerSchema,
        IReadOnlyList<string> ownerKeyColumns)
    {
        var sources = new List<ComposedGroup>(groups.Count);
        var joins = new List<ComposedJoin>();
        var seenAliases = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var src = ComposedTextSource.Build(group, ownerTable, ownerSchema, ownerKeyColumns);
            sources.Add(new ComposedGroup(group, src));
            foreach (var join in src.Joins)
            {
                if (seenAliases.Add(join.Alias))
                    joins.Add(join);
            }
        }

        return new ComposedGroups(sources, joins, joins.Count > 0);
    }

    private static string SelectKeyColumns(
        ComposedGroups composed,
        IReadOnlyList<string> keyColumns,
        IReadOnlyList<string> escapedKeys) =>
        composed.HasJoins
            ? string.Join(", ", escapedKeys.Select(OwnerQualify))
            : string.Join(", ", escapedKeys.Select(k => $"\"{k}\""));

    private static void AppendComposedTail(
        StringBuilder sb,
        ComposedGroups composed,
        IReadOnlyList<string> keyColumns)
    {
        AppendJoins(sb, composed);
        if (composed.HasJoins)
            AppendGroupByInline(sb, keyColumns);
    }

    private static void AppendJoins(StringBuilder sb, ComposedGroups composed)
    {
        if (!composed.HasJoins)
            return;

        sb.Append(' ').Append('"').Append(ComposedTextSource.OwnerAlias).Append('"');
        foreach (var join in composed.Joins)
        {
            sb.AppendLine();
            sb.Append("LEFT JOIN ").Append(Qualify(join.Schema, join.TableName))
              .Append(" \"").Append(Escape(join.Alias)).Append("\" ON ").Append(join.OnClause);
        }
    }

    private static void AppendGroupBy(StringBuilder sb, ComposedGroups composed, IReadOnlyList<string> keyColumns)
    {
        if (!composed.HasJoins)
            return;
        sb.Append("GROUP BY ").Append(string.Join(", ", keyColumns.Select(k => OwnerQualify(Escape(k))))).AppendLine();
    }

    private static void AppendGroupByInline(StringBuilder sb, IReadOnlyList<string> keyColumns)
    {
        sb.AppendLine();
        sb.Append("GROUP BY ").Append(string.Join(", ", keyColumns.Select(k => OwnerQualify(Escape(k)))));
    }

    private static string OwnerQualify(string escapedColumn) =>
        $"\"{ComposedTextSource.OwnerAlias}\".\"{escapedColumn}\"";

    private static string BuildGroupSelectExpression(ComposedGroup composed, bool hasJoins)
    {
        var group = composed.Group;
        var parts = composed.Source.Columns.Select(c =>
        {
            var cfg = c.FullTextConfigOverride ?? group.FullTextConfig;
            var label = c.Weight.ToString();
            var inner = c.Kind switch
            {
                ComposedColumnKind.OwnerLocal when !hasJoins =>
                    $"\"{Escape(c.ColumnName)}\"",
                // Owner-local columns are functionally dependent on the grouped
                // owner key, so they stay bare even under GROUP BY.
                ComposedColumnKind.OwnerLocal =>
                    $"\"{Escape(c.Alias)}\".\"{Escape(c.ColumnName)}\"",
                ComposedColumnKind.Aggregated =>
                    $"string_agg(\"{Escape(c.Alias)}\".\"{Escape(c.ColumnName)}\", ' ')",
                // N:1 scalar from a joined table: single-valued per owner but not
                // covered by the GROUP BY functional dependency, so aggregate it.
                _ => $"min(\"{Escape(c.Alias)}\".\"{Escape(c.ColumnName)}\")",
            };
            return $"setweight(to_tsvector('{cfg}', coalesce({inner}, '')), '{label}')";
        });
        return string.Join(" || ", parts);
    }

    private static string BuildGroupExpression(FullTextGroup group, IReadOnlyList<FullTextGroupProperty> properties)
    {
        var parts = properties
            .Select(p =>
            {
                var config = p.FullTextConfigOverride ?? group.FullTextConfig;
                var col    = Escape(p.ColumnName);
                var weight = p.Weight.ToString();
                return $"setweight(to_tsvector('{config}', coalesce(NEW.\"{col}\", '')), '{weight}')";
            });
        return string.Join(" || ", parts);
    }

    private const int MaxHops = 5;

    public static string CreateChangeTrackingFunctionAndTrigger(
        string joinedTable,
        string? joinedSchema,
        string ownerTable,
        string? ownerSchema,
        IReadOnlyList<string> ownerKeyColumns,
        Ferret.Abstractions.Search.JoinPath joinPath,
        string functionName,
        string triggerName,
        string entityName,
        string groupName,
        string? functionSchema,
        string ferretSchema)
    {
        var hops = joinPath.Hops;
        if (hops.Count == 0 || hops.Count > MaxHops)
            throw new ArgumentException(
                $"Join path must have between 1 and {MaxHops} hops.", nameof(joinPath));

        var joined = Qualify(joinedSchema, joinedTable);
        var owner  = Qualify(ownerSchema,  ownerTable);
        var function = Qualify(functionSchema, functionName);
        var jobs = ReindexJobsTableName(ferretSchema);
        var ownerKeys = ownerKeyColumns.Select(Escape).ToList();
        var entityLit = entityName.Replace("'", "''");
        var groupLit  = groupName.Replace("'", "''");

        var resolveNew = BuildOwnerResolution(hops, owner, ownerKeys, ownerSchema, ownerTable, "NEW");
        var resolveOld = BuildOwnerResolution(hops, owner, ownerKeys, ownerSchema, ownerTable, "OLD");

        // Composite owner keys are '|'-joined into the single text last_id column and
        // decoded by ReindexJobProcessor.DecodeCompositeKey. String key parts may contain
        // '|' or '\', so each part is escaped ('\' -> '\\', '|' -> '\|') BEFORE the join,
        // byte-identical to ReindexJobProcessor.EncodeCompositeKey, so decode round-trips.
        var keyTextExpr = OwnerKeyText(ownerKeys.Count == 1
            ? ["_owner_key"]
            : ownerKeys.Select((_, i) => $"_owner_key_{i}").ToList());

        var sb = new StringBuilder();
        sb.AppendLine($"CREATE OR REPLACE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $$");
        if (ownerKeys.Count == 1)
        {
            sb.AppendLine("DECLARE");
            sb.AppendLine("    _owner_key text;");
        }
        else
        {
            sb.AppendLine("DECLARE");
            foreach (var (_, i) in ownerKeys.Select((k, i) => (k, i)))
                sb.AppendLine($"    _owner_key_{i} text;");
        }
        sb.AppendLine("BEGIN");
        sb.AppendLine("    IF (TG_OP = 'DELETE') THEN");
        AppendResolutionLoop(sb, resolveOld, jobs, entityLit, groupLit, keyTextExpr, ownerKeys);
        sb.AppendLine("    ELSE");
        AppendResolutionLoop(sb, resolveNew, jobs, entityLit, groupLit, keyTextExpr, ownerKeys);
        sb.AppendLine("    END IF;");
        sb.AppendLine("    RETURN NULL;");
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        sb.AppendLine($"CREATE OR REPLACE TRIGGER \"{Escape(triggerName)}\"");
        sb.AppendLine("AFTER INSERT OR UPDATE OR DELETE");
        sb.AppendLine($"ON {joined}");
        sb.AppendLine("FOR EACH ROW EXECUTE FUNCTION");
        sb.AppendLine($"{function}();");

        return sb.ToString();
    }

    /// <summary>
    /// Inline sync for a one-hop <c>[SearchJoin(Sync = JoinSyncMode.Inline)]</c>: one function and
    /// three statement-level triggers (INSERT, UPDATE, DELETE; Postgres allows transition tables on
    /// single-event triggers only) on the joined table. Each statement refreshes the distinct owners
    /// named by its old and new rows with the same per-owner SQL the reindex job runs, in the
    /// writing transaction. An UPDATE refreshes both the old and the new owner, so moving a child
    /// between parents refreshes both. <paramref name="groups"/> is every full-text group of the
    /// owner, as the reindex job recomputes.
    /// </summary>
    internal static string CreateInlineJoinSyncFunctionAndTriggers(
        string joinedTable,
        string? joinedSchema,
        string sidecarTable,
        string? sidecarSchema,
        string ownerTable,
        string? ownerSchema,
        IReadOnlyList<string> ownerKeyColumns,
        Ferret.Abstractions.Search.JoinPath joinPath,
        string columnSuffix,
        IReadOnlyList<FullTextGroup> groups,
        string functionName,
        string triggerName,
        string? functionSchema)
    {
        if (joinPath.Hops.Count != 1)
            throw new ArgumentException(
                $"Inline join sync supports a join path of exactly one hop; got {joinPath.Hops.Count}.", nameof(joinPath));

        var triggers = InlineTriggerNames(triggerName);
        foreach (var (name, _) in triggers)
        {
            if (Encoding.UTF8.GetByteCount(name) > 63)
                throw new ArgumentException(
                    $"Inline sync trigger name '{name}' exceeds the Postgres 63-byte identifier limit; " +
                    "shorten the owner or joined table name.", nameof(triggerName));
        }

        var composed = ComposeGroups(groups, ownerTable, ownerSchema, ownerKeyColumns);
        if (!composed.HasJoins)
            throw new ArgumentException("Groups must include the joined properties the trigger refreshes.", nameof(groups));

        var hop = joinPath.Hops[0];
        var sidecar = Qualify(sidecarSchema, sidecarTable);
        var owner = Qualify(ownerSchema, ownerTable);
        var joined = Qualify(joinedSchema, joinedTable);
        var function = Qualify(functionSchema, functionName);

        // N:1: owners whose FK points at a changed row. 1:N: the changed row's FK names its owner.
        var (ownerColumn, rowColumn) = hop.ForeignKeyOwningSide
            ? (hop.ForeignKeyColumn, hop.ReferencedKeyColumn)
            : (ownerKeyColumns[0], hop.ForeignKeyColumn);
        string Where(params string[] transitionTables) =>
            $"WHERE {OwnerQualify(Escape(ownerColumn))} IN (" +
            string.Join(" UNION ", transitionTables.Select(t => $"SELECT \"{Escape(rowColumn)}\" FROM \"{t}\"")) + ")";

        var ownerOrder = string.Join(", ", ownerKeyColumns.Select(k => OwnerQualify(Escape(k))));
        var sb = new StringBuilder();

        // Lock the owners first (in key order, so one statement's locks are taken in a stable
        // order; transactions that write several owners' children in different orders can still
        // deadlock, 40P01, and callers retry), then
        // refresh in a separate statement: under READ COMMITTED it takes a fresh snapshot, so a
        // concurrent writer's committed children are included instead of being overwritten.
        // NO KEY UPDATE does not block the KEY SHARE locks child-row FK checks take.
        void Branch(string where)
        {
            sb.AppendLine($"PERFORM 1 FROM {owner} \"{ComposedTextSource.OwnerAlias}\" {where} ORDER BY {ownerOrder} FOR NO KEY UPDATE;");
            AppendOwnerRefresh(sb, sidecar, owner, ownerKeyColumns, columnSuffix, composed, where);
            sb.AppendLine(";");
        }

        sb.AppendLine($"CREATE OR REPLACE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $$");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    IF (TG_OP = 'INSERT') THEN");
        Branch(Where(NewRows));
        sb.AppendLine("    ELSIF (TG_OP = 'UPDATE') THEN");
        Branch(Where(NewRows, OldRows));
        sb.AppendLine("    ELSE");
        Branch(Where(OldRows));
        sb.AppendLine("    END IF;");
        sb.AppendLine("    RETURN NULL;");
        sb.AppendLine("END;");
        sb.AppendLine("$$;");

        foreach (var (name, evt) in triggers)
        {
            var referencing = evt switch
            {
                "INSERT" => $"NEW TABLE AS \"{NewRows}\"",
                "UPDATE" => $"OLD TABLE AS \"{OldRows}\" NEW TABLE AS \"{NewRows}\"",
                _ => $"OLD TABLE AS \"{OldRows}\"",
            };
            sb.AppendLine($"CREATE OR REPLACE TRIGGER \"{Escape(name)}\"");
            sb.AppendLine($"AFTER {evt} ON {joined}");
            sb.AppendLine($"REFERENCING {referencing}");
            sb.AppendLine("FOR EACH STATEMENT EXECUTE FUNCTION");
            sb.AppendLine($"{function}();");
        }

        return sb.ToString();
    }

    internal static string DropInlineJoinSyncFunctionAndTriggers(
        string joinedTable,
        string? joinedSchema,
        string? functionSchema,
        string functionName,
        string triggerName)
    {
        var joined = Qualify(joinedSchema, joinedTable);
        var sb = new StringBuilder();
        foreach (var (name, _) in InlineTriggerNames(triggerName))
            sb.Append($"DROP TRIGGER IF EXISTS \"{Escape(name)}\" ON {joined};\n");
        sb.Append($"DROP FUNCTION IF EXISTS {Qualify(functionSchema, functionName)}();\n");
        return sb.ToString();
    }

    private const string NewRows = "_ferret_new";
    private const string OldRows = "_ferret_old";

    private static (string Name, string Event)[] InlineTriggerNames(string triggerName) =>
    [
        (triggerName + "_ins", "INSERT"),
        (triggerName + "_upd", "UPDATE"),
        (triggerName + "_del", "DELETE"),
    ];

    public static string DropChangeTrackingFunctionAndTrigger(
        string joinedTable,
        string? joinedSchema,
        string? functionSchema,
        string functionName,
        string triggerName)
    {
        var joined = Qualify(joinedSchema, joinedTable);
        return $"DROP TRIGGER IF EXISTS \"{Escape(triggerName)}\" ON {joined};\n" +
               $"DROP FUNCTION IF EXISTS {Qualify(functionSchema, functionName)}();\n";
    }

    private sealed record OwnerResolution(string Query, IReadOnlyList<string> SelectColumns);

    private static OwnerResolution BuildOwnerResolution(
        IReadOnlyList<Ferret.Abstractions.Search.JoinHop> hops,
        string owner,
        IReadOnlyList<string> ownerKeys,
        string? ownerSchema,
        string ownerTable,
        string row)
    {
        var lastHop = hops[^1];

        // Direct 1:N: the changed row carries the owner FK column verbatim.
        if (hops.Count == 1 && !lastHop.ForeignKeyOwningSide)
        {
            var selects = new List<string> { $"{row}.\"{Escape(lastHop.ForeignKeyColumn)}\"" };
            return new OwnerResolution(Query: string.Empty, SelectColumns: selects);
        }

        const string ownerAlias = "o";
        var sb = new StringBuilder();
        sb.Append("SELECT DISTINCT ")
          .Append(string.Join(", ", ownerKeys.Select(k => $"\"{ownerAlias}\".\"{k}\"")))
          .Append(" FROM ").Append(owner).Append(" \"").Append(ownerAlias).Append('"');

        // Alias each intermediate table (all hops except the changed one).
        var aliases = new string[hops.Count];
        for (var i = 0; i < hops.Count; i++)
            aliases[i] = "h" + i;

        var prevAlias = ownerAlias;
        var prevKey = ownerKeys[0];
        for (var i = 0; i < hops.Count - 1; i++)
        {
            var hop = hops[i];
            var alias = aliases[i];
            var table = Qualify(hop.Schema, hop.TableName);
            string on = hop.ForeignKeyOwningSide
                ? $"\"{alias}\".\"{Escape(hop.ReferencedKeyColumn)}\" = \"{prevAlias}\".\"{Escape(hop.ForeignKeyColumn)}\""
                : $"\"{alias}\".\"{Escape(hop.ForeignKeyColumn)}\" = \"{prevAlias}\".\"{Escape(prevKey)}\"";
            sb.Append(" JOIN ").Append(table).Append(" \"").Append(alias).Append("\" ON ").Append(on);
            prevAlias = alias;
            prevKey = hop.ReferencedKeyColumn;
        }

        // Link the last (changed) row to the previous table via the row variable.
        string where = lastHop.ForeignKeyOwningSide
            ? $"\"{prevAlias}\".\"{Escape(lastHop.ForeignKeyColumn)}\" = {row}.\"{Escape(lastHop.ReferencedKeyColumn)}\""
            : $"{row}.\"{Escape(lastHop.ForeignKeyColumn)}\" = \"{prevAlias}\".\"{Escape(prevKey)}\"";
        sb.Append(" WHERE ").Append(where);

        return new OwnerResolution(
            Query: sb.ToString(),
            SelectColumns: ownerKeys.Select(k => $"\"{ownerAlias}\".\"{k}\"").ToList());
    }

    private static void AppendResolutionLoop(
        StringBuilder sb,
        OwnerResolution resolution,
        string jobs,
        string entityLit,
        string groupLit,
        string keyTextExpr,
        IReadOnlyList<string> ownerKeys)
    {
        if (resolution.Query.Length == 0)
        {
            // Direct: owner key is a single scalar expression off NEW/OLD.
            var expr = resolution.SelectColumns[0];
            sb.AppendLine($"        IF {expr} IS NOT NULL THEN");
            sb.AppendLine($"            INSERT INTO {jobs} (\"entity\", \"group_name\", \"status\", \"batch_size\", \"last_id\")");
            sb.AppendLine($"            SELECT '{entityLit}', '{groupLit}', 'pending', 0, {expr}::text");
            sb.AppendLine("            WHERE NOT EXISTS (");
            sb.AppendLine($"                SELECT 1 FROM {jobs}");
            sb.AppendLine($"                WHERE \"entity\" = '{entityLit}' AND \"group_name\" = '{groupLit}'");
            sb.AppendLine($"                  AND \"status\" = 'pending' AND \"last_id\" = {expr}::text");
            sb.AppendLine("            );");
            sb.AppendLine("        END IF;");
            return;
        }

        var keyVars = ownerKeys.Count == 1
            ? "_owner_key"
            : string.Join(", ", ownerKeys.Select((_, i) => $"_owner_key_{i}"));

        sb.AppendLine($"        FOR {keyVars} IN");
        sb.AppendLine("            " + resolution.Query);
        sb.AppendLine("        LOOP");
        sb.AppendLine($"            INSERT INTO {jobs} (\"entity\", \"group_name\", \"status\", \"batch_size\", \"last_id\")");
        sb.AppendLine($"            SELECT '{entityLit}', '{groupLit}', 'pending', 0, {keyTextExpr}");
        sb.AppendLine("            WHERE NOT EXISTS (");
        sb.AppendLine($"                SELECT 1 FROM {jobs}");
        sb.AppendLine($"                WHERE \"entity\" = '{entityLit}' AND \"group_name\" = '{groupLit}'");
        sb.AppendLine($"                  AND \"status\" = 'pending' AND \"last_id\" = {keyTextExpr}");
        sb.AppendLine("            );");
        sb.AppendLine("        END LOOP;");
    }

    public const string ReindexJobsTable = "ferret_reindex_jobs";

    public static string ReindexJobsTableName(string ferretSchema) => Qualify(ferretSchema, ReindexJobsTable);

    public static string EnsureReindexJobsTable(string ferretSchema) =>
        (ferretSchema == "public" ? "" : $"CREATE SCHEMA IF NOT EXISTS \"{Escape(ferretSchema)}\";\n") + $"""
        CREATE TABLE IF NOT EXISTS {ReindexJobsTableName(ferretSchema)} (
            "id" bigserial PRIMARY KEY,
            "entity" text NOT NULL,
            "group_name" text NOT NULL,
            "status" text NOT NULL,
            "batch_size" int NOT NULL,
            "last_id" text,
            "enqueued_at" timestamptz NOT NULL DEFAULT now(),
            "started_at" timestamptz,
            "finished_at" timestamptz,
            "error" text
        );
        """ + "\n";

    public static string EnqueueReindexJob(string ferretSchema, string entity, string group, int batchSize)
    {
        var entityLit = entity.Replace("'", "''");
        var groupLit  = group.Replace("'", "''");
        return $"INSERT INTO {ReindexJobsTableName(ferretSchema)} (\"entity\", \"group_name\", \"status\", \"batch_size\") " +
               $"VALUES ('{entityLit}', '{groupLit}', 'pending', {batchSize});\n";
    }

    internal static string DropSidecarTable(string sidecarTable, string? sidecarSchema) =>
        $"DROP TABLE IF EXISTS {Qualify(sidecarSchema, sidecarTable)};\n";

    private static string Qualify(string? schema, string table) =>
        schema is null ? $"\"{Escape(table)}\"" : $"\"{Escape(schema)}\".\"{Escape(table)}\"";

    private static string Escape(string identifier) => identifier.Replace("\"", "\"\"");
}
