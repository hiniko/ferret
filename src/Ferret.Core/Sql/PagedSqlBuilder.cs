using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;

namespace Ferret.Core.Sql;

internal static class PagedSqlBuilder
{
    /// <summary>
    /// The scope predicate of an unfiltered source scope (<see cref="SourceScoping.Always"/>, no
    /// filters): restrict side-table candidates to rows visible in the source table, nothing more.
    /// </summary>
    public const string UnfilteredScope = "TRUE";

    /// <summary>
    /// Compiles one clause. <paramref name="trusted"/> clauses are server-declared (base filters):
    /// they skip the <c>[Filterable]</c> and operator checks but must still name a mapped property.
    /// <paramref name="fromWire"/> says whether the clause came from a request (faults become
    /// <see cref="FerretQueryException"/>) or from server code (faults are misconfiguration,
    /// <see cref="InvalidOperationException"/>).
    /// </summary>
    public static SqlFragment CompileFilter(
        FilterClause filter, EntityMetadata meta, int parameterIndex,
        string? tableAlias = null, string parameterPrefix = "p", bool trusted = false, bool fromWire = true)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(meta);
        fromWire &= !trusted;

        if (trusted)
        {
            // ponytail: FilterClause carries no base-filter name; the engine validates with the name first.
            if (!meta.ColumnByPropertyName.ContainsKey(filter.Field))
                throw new InvalidOperationException(
                    $"Base filter on '{meta.TableName}' names unknown property '{filter.Field}'.");
        }
        else if (!meta.Filterable.TryGetValue(filter.Field, out var rule))
        {
            throw Fault(fromWire, FerretFaultKind.NotFilterable, filter.Field, null, "not filterable");
        }
        else if (rule.Operators.Length > 0 && Array.IndexOf(rule.Operators, filter.Operator) < 0)
        {
            var op = WireOperator(filter.Operator);
            throw Fault(fromWire, FerretFaultKind.OperatorNotAllowed, filter.Field, op, $"operator '{op}' not allowed");
        }

        var quoted = meta.Dialect.QuoteIdentifier(meta.ColumnByPropertyName[filter.Field]);
        var col = tableAlias is null ? quoted : $"{tableAlias}.{quoted}";
        var clr = meta.ClrTypeByPropertyName[filter.Field];
        var paramName = $"@{parameterPrefix}{parameterIndex}";

        if (filter.Operator is FilterOperator.IsNull or FilterOperator.NotNull)
        {
            var nullSql = filter.Operator == FilterOperator.IsNull ? $"{col} IS NULL" : $"{col} IS NOT NULL";
            return new SqlFragment(nullSql, [], parameterIndex);
        }

        if (filter.Operator == FilterOperator.In)
        {
            var raws = filter.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (raws.Length == 0)
                throw Fault(fromWire, FerretFaultKind.InvalidValue, filter.Field, filter.Value, "operator 'in' requires at least one value");
            var u = Nullable.GetUnderlyingType(clr) ?? clr;
            if (u == typeof(DateTime) || u.IsEnum)
            {
                // No array form: an unknown-typed timestamp array does not infer, and an enum[] binds as integers.
                // One parameter per value binds exactly as `eq` does, and keeps the column indexable.
                var values = raws.Select(r => ConvertFilterValue(r, u, filter.Field, fromWire)).ToList();
                var names = string.Join(", ", values.Select((_, i) => $"@{parameterPrefix}{parameterIndex + i}"));
                return new SqlFragment($"{col} IN ({names})", values, parameterIndex);
            }
            var arr = BuildTypedArray(raws, clr, filter.Field, fromWire);
            return new SqlFragment($"{col} = {meta.Dialect.ArrayParameter(paramName)}", [arr], parameterIndex);
        }

        var value = ConvertFilterValue(filter.Value, clr, filter.Field, fromWire);
        // Contains is a substring match: escape ILIKE metacharacters in the user value so
        // "50%" matches literally instead of acting as a wildcard (default escape is backslash).
        if (filter.Operator == FilterOperator.Contains && value is string sv)
            value = sv.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var sql = filter.Operator switch
        {
            FilterOperator.Equals             => $"{col} = {paramName}",
            FilterOperator.NotEquals          => $"{col} <> {paramName}",
            FilterOperator.GreaterThan        => $"{col} > {paramName}",
            FilterOperator.GreaterThanOrEqual => $"{col} >= {paramName}",
            FilterOperator.LessThan           => $"{col} < {paramName}",
            FilterOperator.LessThanOrEqual    => $"{col} <= {paramName}",
            FilterOperator.Contains           => $"{col} ILIKE '%' || {paramName} || '%'",
            _ => throw new NotSupportedException($"Filter operator {filter.Operator} not supported.")
        };

        return new SqlFragment(sql, [value], parameterIndex);
    }

    /// <summary>
    /// Compiles caller <paramref name="filters"/> and server-side <paramref name="trusted"/>
    /// clauses into one AND-joined fragment whose parameters start at
    /// <paramref name="parameterIndex"/>; <c>null</c> when both lists are empty.
    /// </summary>
    public static SqlFragment? CompileFilters(
        IReadOnlyList<FilterClause> filters, IReadOnlyList<FilterClause> trusted, EntityMetadata meta,
        int parameterIndex = 0, string? tableAlias = null, string parameterPrefix = "p", bool fromWire = true)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(trusted);
        if (filters.Count == 0 && trusted.Count == 0) return null;

        var sql = new List<string>();
        var parameters = new List<object?>();
        foreach (var (f, isTrusted) in filters.Select(f => (f, false)).Concat(trusted.Select(f => (f, true))))
        {
            var frag = CompileFilter(f, meta, parameterIndex + parameters.Count, tableAlias, parameterPrefix, isTrusted, fromWire);
            sql.Add(frag.Sql);
            parameters.AddRange(frag.Parameters);
        }
        return new SqlFragment(string.Join(" AND ", sql), parameters, parameterIndex);
    }

    private static Array BuildTypedArray(string[] raws, Type clrType, string field, bool fromWire)
    {
        var u = Nullable.GetUnderlyingType(clrType) ?? clrType;
        var arr = Array.CreateInstance(u, raws.Length);
        for (var i = 0; i < raws.Length; i++)
            arr.SetValue(ConvertFilterValue(raws[i], u, field, fromWire), i);
        return arr;
    }

    public static SqlFragment CompileSort(SortClause sort, EntityMetadata meta, string? tableAlias = null)
    {
        ArgumentNullException.ThrowIfNull(sort);
        ArgumentNullException.ThrowIfNull(meta);

        if (!meta.Sortable.Contains(sort.Field))
        {
            throw new FerretQueryException(new FerretFault("sort", sort.Field, FerretFaultKind.NotSortable, null, "not sortable"));
        }

        var col = meta.Dialect.QuoteIdentifier(meta.ColumnByPropertyName[sort.Field]);
        if (tableAlias is not null) col = $"{tableAlias}.{col}";
        var dir = sort.Direction == SortDirection.Descending ? "DESC" : "ASC";
        var nulls = meta.NullableSortable.TryGetValue(sort.Field, out var n)
            ? n switch { Nulls.First => " NULLS FIRST", Nulls.Last => " NULLS LAST", _ => "" }
            : "";
        return new SqlFragment($"{col} {dir}{nulls}", []);
    }

    /// <summary>
    /// A cursor sort must pass <see cref="CompileSort"/> and hold at most one nullable column, which
    /// must declare its NULL placement.
    /// </summary>
    internal static void ValidateCursorSort(EntityMetadata meta, IReadOnlyList<SortClause> sort)
    {
        var seenNullable = false;
        foreach (var clause in sort)
        {
            _ = CompileSort(clause, meta);
            if (!meta.NullableSortable.TryGetValue(clause.Field, out var nulls)) continue;
            if (nulls == Nulls.Unspecified || seenNullable)
                throw new FerretQueryException(new FerretFault("sort", clause.Field, FerretFaultKind.NotCursorSortable, null, "cannot order a cursor page"));
            seenNullable = true;
        }
    }

    public static SqlFragment BuildSelectIds(
        EntityMetadata meta,
        IReadOnlyList<SqlFragment> filterFragments,
        IReadOnlyList<SqlFragment> sortFragments,
        int offset,
        int fetch,
        object[]? candidateIds,
        bool includeCount)
    {
        ArgumentNullException.ThrowIfNull(meta);
        var sql = new StringBuilder();
        var parameters = new List<object?>();

        var idCol = meta.Dialect.QuoteIdentifier(meta.IdColumnName);
        sql.Append("SELECT ").Append(idCol);
        if (includeCount) sql.Append(", ").Append(meta.Dialect.CountOverWindow()).Append(" AS total_count");
        sql.AppendLine();
        sql.Append("FROM ").AppendLine(meta.QuotedTable);

        var where = new List<string>();
        foreach (var f in filterFragments)
        {
            where.Add(f.Sql);
            parameters.AddRange(f.Parameters);
        }
        if (candidateIds is not null) where.Add($"{idCol} = {meta.Dialect.ArrayParameter("@candidate_ids")}");
        if (where.Count > 0) sql.Append("WHERE ").AppendLine(string.Join(" AND ", where));

        var order = sortFragments.Select(s => s.Sql).Append($"{idCol} ASC").ToList();
        sql.Append("ORDER BY ").AppendLine(string.Join(", ", order));
        sql.Append(meta.Dialect.PagingClause(fetch, offset));
        return new SqlFragment(sql.ToString(), parameters);
    }

    public static IReadOnlyList<SortClause> EnsureTiebreaker(EntityMetadata meta, IReadOnlyList<SortClause> sort)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(sort);

        var leadingDirection = sort.Count > 0 ? sort[^1].Direction : SortDirection.Ascending;
        var result = new List<SortClause>(sort);
        var present = new HashSet<string>(result.Select(s => s.Field), StringComparer.Ordinal);
        foreach (var part in meta.Key)
        {
            if (!present.Add(part.PropertyName)) continue;
            result.Add(new SortClause { Field = part.PropertyName, Direction = leadingDirection });
        }
        return result.Count == sort.Count ? sort : result;
    }

    private static readonly ConcurrentDictionary<PropertyInfo, bool> NullableProps = new();

    private static bool AllowsNull(PropertyInfo prop) =>
        NullableProps.GetOrAdd(prop, static p => new NullabilityInfoContext().Create(p).ReadState != NullabilityState.NotNull);

    public static SqlFragment BuildCursorPredicate(
        EntityMetadata meta,
        IReadOnlyList<SortClause> sortWithTiebreaker,
        CursorPayload cursor,
        CursorDirection direction,
        int parameterIndex)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(sortWithTiebreaker);
        ArgumentNullException.ThrowIfNull(cursor);

        if (direction == CursorDirection.None)
            throw new InvalidOperationException("Cursor predicate requires Forward or Backward direction.");
        if (sortWithTiebreaker.Count == 0)
            throw new InvalidOperationException("Cursor predicate requires at least one sort column (a PK tiebreaker is added by EnsureTiebreaker).");

        var totalValues = sortWithTiebreaker.Count;
        // A forged or old cursor is user input: every fault below is an InvalidCursorException.
        const string Invalid = "cursor invalid for current sort/filter; restart without cursor";
        // SortKeys cover the leading (user-sort) columns; trailing columns are appended key parts,
        // looked up by property name so a key already in the user sort is not paired twice.
        if (cursor.SortKeys.Count > totalValues || cursor.PrimaryKeys.Count != meta.Key.Count)
            throw new InvalidCursorException(Invalid, CursorParameter(direction));

        var parameters = new List<object?>();
        var cols = new string[totalValues];
        var ops = new char[totalValues];
        // Placeholder per column; null when the anchor row's value was SQL NULL (binds nothing).
        var ps = new string?[totalValues];
        // A key part, a non-nullable value type, or a reference type declared non-null cannot hold
        // NULL; anything else might.
        var notNull = new bool[totalValues];
        for (int i = 0; i < totalValues; i++)
        {
            var field = sortWithTiebreaker[i].Field;
            cols[i] = meta.Dialect.QuoteIdentifier(meta.ColumnByPropertyName[field]);
            // Forward past a descending column means "smaller"; Backward is the mirror.
            var desc = sortWithTiebreaker[i].Direction == SortDirection.Descending;
            ops[i] = (direction == CursorDirection.Forward) != desc ? '>' : '<';
            var isKey = meta.Key.Any(k => k.PropertyName == field);
            string? raw;
            Type clr;
            if (i < cursor.SortKeys.Count)
            {
                raw = cursor.SortKeys[i];
                clr = meta.ClrTypeByPropertyName[field];
                // ponytail: a property declared non-null in C# is treated as non-null (row-value form, can seek
                // a btree). If the DB holds NULL there, paging still works but takes the null-aware form
                // once a NULL anchor appears, losing the index seek; ASC from a non-null anchor ends early at
                // the NULLs. Consumer action: annotate nullable sort columns as nullable (`string?`).
                // Unknown (oblivious) counts as nullable.
                notNull[i] = isKey
                    || (clr.IsValueType && Nullable.GetUnderlyingType(clr) is null)
                    || (!clr.IsValueType && meta.EntityType?.GetProperty(field) is { } prop && !AllowsNull(prop));
            }
            else
            {
                var keyIndex = -1;
                for (var k = 0; k < meta.Key.Count; k++)
                    if (meta.Key[k].PropertyName == field) { keyIndex = k; break; }
                if (keyIndex < 0) throw new InvalidCursorException(Invalid, CursorParameter(direction));
                raw = cursor.PrimaryKeys[keyIndex];
                clr = meta.Key[keyIndex].ClrType;
                notNull[i] = true;
            }
            if (raw is null)
            {
                // Forged on a key or a non-nullable value type: reject. On a reference type declared
                // non-null the DB holds NULL anyway, so take the null-aware form rather than 400 every time.
                if (isKey || i >= cursor.SortKeys.Count || (clr.IsValueType && Nullable.GetUnderlyingType(clr) is null))
                    throw new InvalidCursorException(Invalid, CursorParameter(direction));
                notNull[i] = false;
                continue;
            }
            try { parameters.Add(ConvertFilterValue(raw, clr, "cursor", fromWire: true, lenientEnum: true)); }
            catch (FerretQueryException)
            {
                throw new InvalidCursorException(Invalid, CursorParameter(direction));
            }
            ps[i] = $"@p{parameterIndex + parameters.Count - 1}";
        }

        // Postgres sorts NULL above every value (ASC NULLS LAST, DESC NULLS FIRST), and the
        // backward walk flips both, so "after" a column value v means:
        //   '>' : v NULL -> nothing;     v set -> col > v, plus NULLs if the column may hold them
        //   '<' : v NULL -> col NOT NULL; v set -> col < v (a NULL never compares smaller)
        // The rows are the lexicographic OR of "equal on every earlier column, after on this one".
        // The longest trailing run of NULL-free, same-direction columns keeps the index-friendly
        // row-value comparison.
        var suffix = totalValues;
        while (suffix > 0 && notNull[suffix - 1] && ps[suffix - 1] is not null && ops[suffix - 1] == ops[^1])
            suffix--;

        var terms = new List<string>();
        void Term(int i, string after) => terms.Add(string.Join(" AND ", Enumerable.Range(0, i)
            .Select(j => ps[j] is null ? $"{cols[j]} IS NULL" : $"{cols[j]} = {ps[j]}")
            .Append(after)));
        for (int i = 0; i < suffix; i++)
        {
            if (ps[i] is null)
            {
                if (ops[i] == '<') Term(i, $"{cols[i]} IS NOT NULL");
                continue;
            }
            Term(i, $"{cols[i]} {ops[i]} {ps[i]}");
            if (ops[i] == '>' && !notNull[i]) Term(i, $"{cols[i]} IS NULL");
        }
        if (suffix < totalValues)
            Term(suffix, suffix == totalValues - 1
                ? $"{cols[suffix]} {ops[suffix]} {ps[suffix]}"
                : $"({string.Join(", ", cols[suffix..])}) {ops[suffix]} ({string.Join(", ", ps[suffix..])})");

        var sql = suffix == 0
            ? terms[0]
            : terms.Count == 0 ? "FALSE" : $"({string.Join(" OR ", terms.Select(t => $"({t})"))})";
        return new SqlFragment(sql, parameters, parameterIndex);
    }

    /// <summary>
    /// The whole id query for one cursor page. <paramref name="filter"/>'s parameters are <c>@p0</c>..; anchor
    /// values follow. <paramref name="direction"/> None walks forward; a null <paramref name="anchor"/> is the
    /// first page in that direction. <see cref="ValidateCursorSort"/> has run: at most one sort column is in
    /// <see cref="EntityMetadata.NullableSortable"/>. That column splits the page into two NULL-pure ranges,
    /// N (<c>c IS NOT NULL</c>) and Z (<c>c IS NULL</c>), each read in plain index order and merged by the
    /// declared placement. Placement is absolute, so a backward walk meets the ranges in reverse order.
    /// </summary>
    internal static SqlFragment BuildCursorPage(
        EntityMetadata meta, SqlFragment? filter, IReadOnlyList<SortClause> sortWithTiebreaker,
        CursorPayload? anchor, CursorDirection direction, int fetch)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(sortWithTiebreaker);
        if (sortWithTiebreaker.Count == 0)
            throw new InvalidOperationException("Cursor page requires at least one sort column (a PK tiebreaker is added by EnsureTiebreaker).");

        var forward = direction != CursorDirection.Backward;
        var n = sortWithTiebreaker.Count;
        var cols = new string[n];
        var ops = new char[n];
        // Placeholder per column; null when the anchor row's value was SQL NULL (binds nothing).
        var ps = new string?[n];
        var nullable = -1;
        for (var i = 0; i < n; i++)
        {
            var field = sortWithTiebreaker[i].Field;
            cols[i] = meta.Dialect.QuoteIdentifier(meta.ColumnByPropertyName[field]);
            // Forward past a descending column means "smaller"; Backward is the mirror.
            ops[i] = forward != (sortWithTiebreaker[i].Direction == SortDirection.Descending) ? '>' : '<';
            if (!meta.NullableSortable.ContainsKey(field)) continue;
            if (nullable >= 0)
                throw new InvalidOperationException("A cursor sort holds at most one nullable column; ValidateCursorSort must run first.");
            nullable = i;
        }

        var parameters = new List<object?>(filter?.Parameters ?? []);
        if (anchor is not null)
        {
            // A forged or old cursor is user input: every fault below is an InvalidCursorException.
            const string Invalid = "cursor invalid for current sort/filter; restart without cursor";
            var wire = CursorParameter(direction);
            // SortKeys cover the leading (user-sort) columns; trailing columns are appended key parts,
            // looked up by property name so a key already in the user sort is not paired twice.
            if (anchor.SortKeys.Count > n || anchor.PrimaryKeys.Count != meta.Key.Count)
                throw new InvalidCursorException(Invalid, wire);
            for (var i = 0; i < n; i++)
            {
                var field = sortWithTiebreaker[i].Field;
                string? raw;
                Type clr;
                if (i < anchor.SortKeys.Count)
                {
                    raw = anchor.SortKeys[i];
                    clr = meta.ClrTypeByPropertyName[field];
                }
                else
                {
                    var keyIndex = -1;
                    for (var k = 0; k < meta.Key.Count; k++)
                        if (meta.Key[k].PropertyName == field) { keyIndex = k; break; }
                    if (keyIndex < 0) throw new InvalidCursorException(Invalid, wire);
                    raw = anchor.PrimaryKeys[keyIndex];
                    clr = meta.Key[keyIndex].ClrType;
                }
                if (raw is null)
                {
                    // Only the declared nullable column can hold NULL; key parts never do.
                    if (i != nullable) throw new InvalidCursorException(Invalid, wire);
                    continue;
                }
                try { parameters.Add(ConvertFilterValue(raw, clr, "cursor", fromWire: true, lenientEnum: true)); }
                catch (FerretQueryException)
                {
                    throw new InvalidCursorException(Invalid, wire);
                }
                ps[i] = $"@p{parameters.Count - 1}";
            }
        }

        const string True = "TRUE", False = "FALSE";

        // Rows strictly after (or, orEqual, at or after) the anchor on columns idx, every one bound.
        // Same-direction columns keep the index-friendly row-value comparison; mixed directions expand
        // into the lexicographic OR of "equal on every earlier column, after on this one", keeping the
        // longest same-direction tail as one row-value term.
        string Keyset(int[] idx, bool orEqual)
        {
            if (idx.Length == 0) return orEqual ? True : False;
            var tailOp = ops[idx[^1]];
            var suffix = idx.Length;
            while (suffix > 0 && ops[idx[suffix - 1]] == tailOp) suffix--;
            var op = orEqual ? $"{tailOp}=" : $"{tailOp}";
            var tail = idx[suffix..];
            var last = tail.Length == 1
                ? $"{cols[tail[0]]} {op} {ps[tail[0]]}"
                : $"({string.Join(", ", tail.Select(k => cols[k]))}) {op} ({string.Join(", ", tail.Select(k => ps[k]))})";
            if (suffix == 0) return last;
            string Term(int t, string after) =>
                string.Join(" AND ", idx[..t].Select(k => $"{cols[k]} = {ps[k]}").Append(after));
            var terms = Enumerable.Range(0, suffix)
                .Select(t => Term(t, $"{cols[idx[t]]} {ops[idx[t]]} {ps[idx[t]]}"))
                .Append(Term(suffix, last));
            return $"({string.Join(" OR ", terms.Select(t => $"({t})"))})";
        }

        string Walk(int i) => $"{cols[i]} {(ops[i] == '>' ? "ASC" : "DESC")}";
        var walk = string.Join(", ", Enumerable.Range(0, n).Select(Walk));
        var paging = meta.Dialect.PagingClause(fetch, 0);
        var keys = meta.Key.Select(k => meta.Dialect.QuoteIdentifier(k.ColumnName)).ToList();

        string Query(string projection, string? predicate)
        {
            var where = new List<string>();
            if (filter is { } f) where.Add(f.Sql);
            if (predicate is not null and not True) where.Add(predicate);
            var whereSql = where.Count > 0 ? $" WHERE {string.Join(" AND ", where)}" : "";
            return $"SELECT {projection} FROM {meta.QuotedTable}{whereSql} ORDER BY {walk} {paging}";
        }

        var keySelect = string.Join(", ", keys);
        var all = Enumerable.Range(0, n).ToArray();
        if (nullable < 0)
            return new SqlFragment(Query(keySelect, anchor is null ? null : Keyset(all, orEqual: false)), parameters);

        // Two NULL-pure ranges. Inside N every c is set; inside Z every c is NULL, so c is inert there.
        var j = nullable;
        var c = cols[j];
        var pre = all[..j];
        var nullsFirstInWalk = (meta.NullableSortable[sortWithTiebreaker[j].Field] == Nulls.First) != !forward;
        string nKeyset, zKeyset;
        if (anchor is null) (nKeyset, zKeyset) = (True, True);
        else if (ps[j] is not null)
            (nKeyset, zKeyset) = (Keyset(all, orEqual: false), Keyset(pre, orEqual: !nullsFirstInWalk));
        else
            (nKeyset, zKeyset) = (Keyset(pre, orEqual: nullsFirstInWalk), Keyset([.. pre, .. all[(j + 1)..]], orEqual: false));

        string Branch(string isNull, string keyset) => keyset == True ? isNull : $"{isNull} AND {keyset}";
        var branches = new List<string>();
        if (nKeyset != False) branches.Add(Branch($"{c} IS NOT NULL", nKeyset));
        if (zKeyset != False) branches.Add(Branch($"{c} IS NULL", zKeyset));

        // Nothing after the anchor in either range (no tiebreaker suffix): an empty page.
        if (branches.Count == 0) return new SqlFragment(Query(keySelect, False), parameters);
        if (branches.Count == 1) return new SqlFragment(Query(keySelect, branches[0]), parameters);

        // The outer ORDER BY reads branch columns, so each branch projects the keys plus every sort column.
        var branchSelect = string.Join(", ", keys.Concat(cols).Distinct());
        var outerOrder = string.Join(", ", pre.Select(Walk)
            .Append(nullsFirstInWalk ? $"{c} IS NOT NULL" : $"{c} IS NULL")
            .Concat(all[j..].Select(Walk)));
        var sql = $"SELECT {keySelect} FROM ({string.Join(" UNION ALL ", branches.Select(b => $"({Query(branchSelect, b)})"))}) p "
            + $"ORDER BY {outerOrder} {paging}";
        return new SqlFragment(sql, parameters);
    }

    /// <summary>The wire parameter a cursor arrived in: <c>before</c> walks backward, anything else is <c>after</c>.</summary>
    public static string CursorParameter(CursorDirection direction) =>
        direction == CursorDirection.Backward ? "before" : "after";

    private static Exception Fault(bool fromWire, FerretFaultKind kind, string field, string? value, string reason) =>
        fromWire
            ? new FerretQueryException(new FerretFault("filter", field, kind, value, reason))
            : new InvalidOperationException($"Server filter on '{field}': {reason}.");

    private static string WireOperator(FilterOperator op) =>
        typeof(FilterOperator).GetField(op.ToString())?.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? op.ToString();

    // Caller-facing type words: CLR type and enum names stay out of messages.
    private static string WireType(Type u) =>
        u == typeof(int) || u == typeof(long) ? "integer"
        : u == typeof(decimal) || u == typeof(double) ? "number"
        : u == typeof(bool) ? "boolean"
        : u == typeof(Guid) ? "uuid"
        : u == typeof(DateTime) || u == typeof(DateTimeOffset) ? "date-time"
        : "value";

    private static object ConvertFilterValue(string raw, Type clrType, string field, bool fromWire, bool lenientEnum = false)
    {
        var u = Nullable.GetUnderlyingType(clrType) ?? clrType;
        try
        {
            if (u == typeof(string)) return raw;
            if (u == typeof(Guid)) return Guid.Parse(raw);
            if (u == typeof(int)) return int.Parse(raw, CultureInfo.InvariantCulture);
            if (u == typeof(long)) return long.Parse(raw, CultureInfo.InvariantCulture);
            if (u == typeof(decimal)) return decimal.Parse(raw, CultureInfo.InvariantCulture);
            if (u == typeof(double)) return double.Parse(raw, CultureInfo.InvariantCulture);
            if (u == typeof(bool)) return bool.Parse(raw);
            if (u == typeof(DateTime))
            {
                // Offset-less values are read as UTC; offsets convert to UTC. Sent as unknown-typed UTC text so
                // Postgres infers timestamptz or timestamp from the column (a typed Kind would fit only one).
                var dt = DateTime.Parse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                return new UtcTimestampText(dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));
            }
            // Npgsql rejects non-zero offsets for timestamptz, so normalise to UTC.
            if (u == typeof(DateTimeOffset))
                return DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime();
            if (u.IsEnum)
            {
                // Cursor anchors are server-written via ToString(): "Read, Write" or an undefined "7".
                if (lenientEnum)
                    return Enum.TryParse(u, raw, ignoreCase: true, out var v) ? v : throw new FormatException();
                // Caller values: member names only (Enum.TryParse also takes "2" and undefined numbers).
                // A [Flags] enum may combine defined names with commas.
                var names = Enum.GetNames(u);
                var parts = u.IsDefined(typeof(FlagsAttribute), false)
                    ? raw.Split(',', StringSplitOptions.TrimEntries)
                    : [raw];
                var matched = parts.Select(x => names.FirstOrDefault(n => string.Equals(n, x, StringComparison.OrdinalIgnoreCase))).ToList();
                return matched.All(n => n is not null) ? Enum.Parse(u, string.Join(',', matched)) : throw new FormatException();
            }
            return Convert.ChangeType(raw, u, CultureInfo.InvariantCulture)
                   ?? throw new FormatException();
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            throw Fault(fromWire, FerretFaultKind.InvalidValue, field, raw, $"'{raw}' is not a valid {WireType(u)}");
        }
    }
}
