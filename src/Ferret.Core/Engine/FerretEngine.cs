using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Engine.Reindex;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ferret.Core.Diagnostics;
using Tags = Ferret.Core.Diagnostics.FerretDiagnostics.Tags;

namespace Ferret.Core.Engine;

internal sealed partial class FerretEngine : IFerretEngine
{
    private readonly EntityRegistry _registry;
    private readonly IReadOnlyList<ISearchBackend> _backends;
    private readonly ILogger<FerretEngine> _logger;
    private readonly FerretRuntimeOptions _options;
    private readonly HybridOptions? _hybridOptions;
    private readonly BaseFilterResolver _baseFilters;
    private readonly IFerretFaultHandler? _faultHandler;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Entity, string Group), string> _activeVectorColumns = new();

    // MaxExactScanRows is a safety // valve for pathological mis-routes, not a latency SLO.
    // Measured exact scans stay in the tens of milliseconds even at hundreds of thousands of rows (see spec),
    // so this only ever fires when the real filtered set is wildly larger than MaxExactScanRows expects.
    // Pre-counting or probing was rejected: measured slower than just running the scan (see
    // spec). Internal + settable so tests can force the fallback path deterministically.
    internal static int ExactScanStatementTimeoutMs { get; set; } = 5_000;

    public FerretEngine(
        EntityRegistry registry,
        IEnumerable<ISearchBackend> backends,
        FerretRuntimeOptions options,
        BaseFilterResolver baseFilters,
        ILogger<FerretEngine>? logger = null,
        HybridOptions? hybridOptions = null,
        IFerretFaultHandler? faultHandler = null)
    {
        ArgumentNullException.ThrowIfNull(baseFilters);
        _registry = registry;
        _backends = backends.ToList();
        _logger = logger ?? NullLogger<FerretEngine>.Instance;
        _options = options;
        _hybridOptions = hybridOptions;
        _baseFilters = baseFilters;
        _faultHandler = faultHandler;
    }

    public async Task<OffsetResult<T>> SearchOffsetAsync<T, TKey>(
        IFerretSession session,
        PagedQuery<T, TKey> query,
        CancellationToken ct = default)
        where T : class
        where TKey : notnull
    {
        try
        {
            return await SearchOffsetCoreAsync(session, query, ct);
        }
        catch (FerretQueryException ex)
        {
            var surfaced = Surface(ex, query.WireFieldName, typeof(T));
            if (surfaced == ex) throw;
            throw surfaced;
        }
    }

    /// <summary>
    /// The one place a public entry point lets a <see cref="FerretQueryException"/> out: a field fault
    /// that names a property of <paramref name="entityType"/> is reported in the wire spelling the
    /// caller sent (any other field is already the caller's raw value), then the
    /// <see cref="IFerretFaultHandler"/> (if any) may replace the exception.
    /// </summary>
    private Exception Surface(FerretQueryException ex, Func<string, string>? toWire, Type? entityType)
    {
        if (toWire is not null && ex.Fault.Field is { } property && entityType?.GetProperty(property) is not null
            && toWire(property) is var wire && wire != property)
            ex = new FerretQueryException(ex.Fault with { Field = wire }, ex) { PropertyName = property };
        ex.WireSpelled |= toWire is not null;
        if (_faultHandler is null || ex.Handled) return ex;
        ex.Handled = true;
        var replacement = _faultHandler.Handle(ex.Fault);
        // A reworded FerretQueryException is the handler's answer: later boundaries must not ask again.
        if (replacement is FerretQueryException reworded)
        {
            reworded.Handled = true;
            reworded.WireSpelled = ex.WireSpelled;
        }
        return replacement ?? ex;
    }

    private async Task<OffsetResult<T>> SearchOffsetCoreAsync<T, TKey>(
        IFerretSession session,
        PagedQuery<T, TKey> query,
        CancellationToken ct)
        where T : class
        where TKey : notnull
    {
        if (query.Mode != PaginationMode.Offset)
            throw new InvalidOperationException(
                $"SearchOffsetAsync invoked with PagedQuery.Mode={query.Mode}; expected {PaginationMode.Offset}.");

        if (query.Limit is < 1 or int.MaxValue)
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                query.Limit.ToString(CultureInfo.InvariantCulture), "must be between 1 and 2147483646"));
        var model = _registry.Get<T>();
        var meta = EntityMetadata.From(model, session.Dialect);
        ValidateAuthoritativeFilters(query, meta);
        query = ApplyAuthoritativeFilters(query);
        ValidateSearchFields(model, query.SearchFields);
        var limit = query.Limit;
        var first = (int)_options.PageNumbering;
        var page = query.Page ?? first;
        if (page < first)
            throw new FerretQueryException(new FerretFault("page", null, FerretFaultKind.OutOfRange,
                page.ToString(CultureInfo.InvariantCulture), $"must be at least {first}"));
        var index = page - first; // internal paths are 0-based
        // Limit >= 1 was validated above. Keep (index + 1) * limit inside int: the offset paths
        // fetch offset + limit + 1 rows, and OFFSET/HasMore math would otherwise wrap negative.
        if (((long)index + 1) * limit >= int.MaxValue)
            throw new FerretQueryException(new FerretFault("page", null, FerretFaultKind.OutOfRange,
                page.ToString(CultureInfo.InvariantCulture), "is too large"));
        var hasSearch = !string.IsNullOrWhiteSpace(query.Search);
        if (hasSearch && model.SearchableProperties.Count == 0)
            throw new FerretQueryException(new FerretFault("q", null, FerretFaultKind.NotSearchable, null,
                "this list does not support search"));

        using var activity = FerretDiagnostics.ActivitySource.StartActivity("ferret.search.offset", ActivityKind.Client);
        activity?.SetTag(Tags.Entity, meta.TableName);
        activity?.SetTag(Tags.Mode, "offset");
        activity?.SetTag(Tags.Limit, limit);
        activity?.SetTag(Tags.Page, page);
        activity?.SetTag(Tags.HasSearch, hasSearch);
        activity?.SetTag(Tags.FilterCount, query.Filter.Count);
        activity?.SetTag(Tags.SortCount, query.Sort.Count);

        var sw = Stopwatch.StartNew();
        try
        {
            var baseClauses = ResolveServerClauses(model, query);
            var result = hasSearch
                ? await ExecuteOffsetSearchAsync<T, TKey>(session, model, meta, query, baseClauses, index, limit, ct)
                : await ExecuteOffsetStandardAsync<T, TKey>(session, model, meta, query, baseClauses, index, limit, ct);
            if (result.TotalCount is not null && result.Items.Count == 0 && index > 0)
            {
                // Past the end of a counted page: the count rides on the page rows, so re-ask for the
                // first page (limit 1, same filters, scope and search) to keep TotalCount intact.
                var probe = hasSearch
                    ? await ExecuteOffsetSearchAsync<T, TKey>(session, model, meta, query, baseClauses, 0, 1, ct)
                    : await ExecuteOffsetStandardAsync<T, TKey>(session, model, meta, query, baseClauses, 0, 1, ct);
                result = result with { TotalCount = probe.TotalCount };
            }
            result = result with { Page = result.Page + first };

            activity?.SetTag(Tags.RowCount, result.Items.Count);
            if (result.TotalCount is { } tagTotal) activity?.SetTag(Tags.TotalCount, tagTotal);
            ObserveSlowQuery(activity, sw, meta.TableName, "offset");
            return result;
        }
        catch (Exception ex)
        {
            RecordFailure(activity, ex, meta.TableName, "offset");
            throw;
        }
    }

    public async Task<CursorResult<T>> SearchCursorAsync<T, TKey>(
        IFerretSession session,
        PagedQuery<T, TKey> query,
        CancellationToken ct = default)
        where T : class
        where TKey : notnull
    {
        try
        {
            return await SearchCursorCoreAsync(session, query, ct);
        }
        catch (FerretQueryException ex)
        {
            var surfaced = Surface(ex, query.WireFieldName, typeof(T));
            if (surfaced == ex) throw;
            throw surfaced;
        }
    }

    private async Task<CursorResult<T>> SearchCursorCoreAsync<T, TKey>(
        IFerretSession session,
        PagedQuery<T, TKey> query,
        CancellationToken ct)
        where T : class
        where TKey : notnull
    {
        if (query.Mode != PaginationMode.Cursor)
            throw new InvalidOperationException(
                $"SearchCursorAsync invoked with PagedQuery.Mode={query.Mode}; expected {PaginationMode.Cursor}.");

        if (query.Limit is < 1 or int.MaxValue)
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                query.Limit.ToString(CultureInfo.InvariantCulture), "must be between 1 and 2147483646"));
        var model = _registry.Get<T>();
        var meta = EntityMetadata.From(model, session.Dialect);
        ValidateAuthoritativeFilters(query, meta);
        query = ApplyAuthoritativeFilters(query);
        ValidateSearchFields(model, query.SearchFields);
        var limit = query.Limit;
        var hasSearch = !string.IsNullOrWhiteSpace(query.Search);
        if (hasSearch && model.SearchableProperties.Count == 0)
            throw new FerretQueryException(new FerretFault("q", null, FerretFaultKind.NotSearchable, null,
                "this list does not support search"));

        using var activity = FerretDiagnostics.ActivitySource.StartActivity("ferret.search.cursor", ActivityKind.Client);
        activity?.SetTag(Tags.Entity, meta.TableName);
        activity?.SetTag(Tags.Mode, "cursor");
        activity?.SetTag(Tags.Limit, limit);
        activity?.SetTag(Tags.HasSearch, hasSearch);
        activity?.SetTag(Tags.FilterCount, query.Filter.Count);
        activity?.SetTag(Tags.SortCount, query.Sort.Count);

        var sw = Stopwatch.StartNew();
        try
        {
            var baseClauses = ResolveServerClauses(model, query);
            var result = hasSearch
                ? await ExecuteSearchCursorAsync<T, TKey>(session, model, meta, query, baseClauses, limit, activity, ct)
                : await ExecuteCursorAsync<T, TKey>(session, model, meta, query, baseClauses, limit, activity, ct);
            activity?.SetTag(Tags.RowCount, result.Items.Count);
            ObserveSlowQuery(activity, sw, meta.TableName, "cursor");
            return result;
        }
        catch (Exception ex)
        {
            RecordFailure(activity, ex, meta.TableName, "cursor");
            throw;
        }
    }

    public async Task ReindexAsync<T>(
        IFerretSession session,
        string group,
        ReindexOptions? options = null,
        CancellationToken ct = default)
        where T : class
    {
        options ??= new ReindexOptions();
        var model = _registry.Get<T>();

        if (session.CurrentTransaction is not null
            || (System.Transactions.Transaction.Current is not null
                && await HasTransactionBlockAsync(await session.OpenConnectionAsync(ct), null, ct)))
            throw new InvalidOperationException(
                "ReindexAsync commits per batch and cannot run inside an open transaction; call it outside the transaction.");

        if (model.VectorGroups.Any(g => g.Name == group))
        {
            var vectorBackend = _backends.OfType<VectorSearchBackend>().FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "ReindexAsync requires the vector search backend. Call UseVectorSearch(...).");
            var vectorOptions = vectorBackend.Options;
            var vgroup = model.VectorGroups.First(g => g.Name == group);

            var vectorRequest = new ReindexRangeRequest
            {
                SidecarTable  = VectorSidecarNaming.TableName(model.TableName, vectorOptions),
                SidecarSchema = vectorOptions.SidecarSchema ?? model.Schema,
                SourceTable   = model.TableName,
                SourceSchema  = model.Schema,
                IdColumn      = model.KeyColumnName,
                KeyColumns    = [.. model.Key.Select(k => k.ColumnName)],
                ColumnSuffix  = vectorOptions.ColumnSuffix,
                Groups        = [],
                VectorGroups  = [vgroup],
                BatchSize     = options.BatchSize ?? vectorOptions.ConcurrentBatchSize,
                BatchDelay    = options.BatchDelay ?? vectorOptions.ConcurrentBatchDelay,
                StartAfterId  = options.StartAfterId,
            };

            var vectorConnection = (NpgsqlConnection)await session.OpenConnectionAsync(ct);
            var provider = vectorBackend.EmbeddingProvider;
            var columnName = VectorSidecarNaming.ColumnName(vgroup.Name, vectorOptions.ColumnSuffix, VectorSidecarNaming.CurrentVersion);
            var entity = ReindexJobIdentity.For(model.Schema, model.TableName);
            VectorVersionRegistry.EnsureConfigDims(provider.Dimensions, vgroup.Dimensions, entity, vgroup.Name);
            await new ReindexJobProcessor(_options.FerretSchema).RunVectorRangeAsync(
                vectorConnection, vectorRequest, provider, ct);

            await VectorVersionRegistry.UpsertActiveAsync(
                vectorConnection, _options.FerretSchema, entity, vgroup.Name,
                provider.ModelId, provider.Dimensions, columnName, ct);
            return;
        }

        var fullText = _backends.OfType<FullTextSearchBackend>().FirstOrDefault()
            ?? throw new InvalidOperationException(
                "ReindexAsync requires the full-text search backend to be registered.");
        var ftOptions = fullText.Options;

        if (!model.FullTextGroups.Any(g => g.Name == group))
            throw new InvalidOperationException(
                $"Entity '{model.TableName}' has no full-text group named '{group}'.");

        var (batchSize, batchDelay) = options.Resolve(ftOptions);

        var request = new ReindexRangeRequest
        {
            SidecarTable  = FullTextSidecarNaming.TableName(model.TableName, ftOptions),
            SidecarSchema = SidecarSchemaOf(ftOptions.SidecarSchema, model),
            SourceTable   = model.TableName,
            SourceSchema  = model.Schema,
            IdColumn      = model.KeyColumnName,
            KeyColumns    = [.. model.Key.Select(k => k.ColumnName)],
            ColumnSuffix  = ftOptions.ColumnSuffix,
            Groups        = model.FullTextGroups,
            BatchSize     = batchSize,
            BatchDelay    = batchDelay,
            StartAfterId  = options.StartAfterId,
            JobGroup      = group,
        };

        var connection = (NpgsqlConnection)await session.OpenConnectionAsync(ct);

        // Migrations create ferret_reindex_jobs only for non-Inline groups and queued joins.
        // Without it a batch cannot re-enqueue owners another transaction holds, so it waits.
        await using (var jobsTable = connection.CreateCommand())
        {
            jobsTable.CommandText = "SELECT to_regclass(@jobs) IS NOT NULL;";
            jobsTable.Parameters.AddWithValue("jobs", FullTextDdlBuilder.ReindexJobsTableName(_options.FerretSchema));
            request = request with { RequeueSkipped = (bool)(await jobsTable.ExecuteScalarAsync(ct))! };
        }

        var processor = new ReindexJobProcessor(_options.FerretSchema);
        await processor.RunRangeAsync(connection, request, onBatchCommitted: null, ct);
    }

    // Cursor-wrapped offset: when a cursor query carries a search term we cannot use
    // keyset pagination (rank order is opaque), so we route through the offset-search
    // machinery and carry the absolute offset inside the opaque cursor token (Version 2).
    //
    // Direction note: the wrapped-offset cursor encodes an ABSOLUTE position. Next/Prev
    // cursors already point at the correct absolute offset, so CursorDirection is ignored
    // on this path — feeding a PrevCursor naturally lands on the previous page.
    private async Task<CursorResult<T>> ExecuteSearchCursorAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int limit, Activity? parent, CancellationToken ct)
        where T : class where TKey : notnull
    {
        PagedSqlBuilder.ValidateCursorSort(meta, query.Sort);
        var fp = CursorFingerprint.Compute(meta.TableName, query.Sort, [.. query.Filter, .. baseClauses],
            [.. meta.Key.Select(k => k.ColumnName)], searchTerm: query.Search!.Trim());

        var offset = 0;
        if (!string.IsNullOrEmpty(query.Cursor))
        {
            CursorPayload decoded;
            try { decoded = CursorToken.Decode(query.Cursor); }
            catch (FormatException)
            {
                throw new InvalidCursorException("cursor token is malformed; restart without cursor",
                    PagedSqlBuilder.CursorParameter(query.CursorDirection));
            }
            if (decoded.Version != 2 || decoded.Fingerprint != fp)
                throw new InvalidCursorException("cursor invalid for current search/sort/filter; restart without cursor",
                    PagedSqlBuilder.CursorParameter(query.CursorDirection));
            offset = decoded.Offset ?? 0;
        }

        var maxOffset = _hybridOptions?.MaxSearchCursorOffset ?? 200;
        if (offset > maxOffset)
            throw new InvalidCursorException("cursor offset exceeds the maximum search-cursor offset; restart without cursor",
                PagedSqlBuilder.CursorParameter(query.CursorDirection));
        parent?.SetTag(Tags.CursorDir, "forward");

        var result = await ExecuteOffsetSearchCoreAsync<T, TKey>(session, model, meta, query with { RequestTotalCount = false }, baseClauses, offset, limit, ct);
        var items = result.Items;

        var (nextCursor, hasMore) = ComputeNextSearchCursor(offset, limit, result.HasMore, maxOffset, fp);

        string? prevCursor = offset > 0
            ? CursorToken.Encode(new CursorPayload { Version = 2, Offset = Math.Max(0, offset - limit), Fingerprint = fp })
            : null;
        var hasPrev = offset > 0;

        return new CursorResult<T>
        {
            Items = items,
            Limit = limit,
            NextCursor = nextCursor,
            PrevCursor = prevCursor,
            HasMore = hasMore,
            HasPrev = hasPrev,
        };
    }

    private async Task<CursorResult<T>> ExecuteCursorAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int limit, Activity? parent, CancellationToken ct)
        where T : class where TKey : notnull
    {
        PagedSqlBuilder.ValidateCursorSort(meta, query.Sort);

        var expectedFp = CursorFingerprint.Compute(meta.TableName, query.Sort, [.. query.Filter, .. baseClauses],
            [.. meta.Key.Select(k => k.ColumnName)]);

        CursorPayload? decoded = null;
        var direction = query.CursorDirection;
        if (!string.IsNullOrEmpty(query.Cursor))
        {
            try { decoded = CursorToken.Decode(query.Cursor); }
            catch (FormatException)
            {
                throw new InvalidCursorException("cursor token is malformed; restart without cursor",
                    PagedSqlBuilder.CursorParameter(query.CursorDirection));
            }
            if (decoded.Fingerprint != expectedFp)
                throw new InvalidCursorException("cursor invalid for current sort/filter; restart without cursor",
                    PagedSqlBuilder.CursorParameter(query.CursorDirection));
            if (decoded.SortKeys.Count != query.Sort.Count)
                throw new InvalidCursorException("cursor invalid for current sort/filter; restart without cursor",
                    PagedSqlBuilder.CursorParameter(query.CursorDirection));
            if (direction == CursorDirection.None)
                direction = CursorDirection.Forward;
        }
        parent?.SetTag(Tags.CursorDir, direction.ToString().ToLowerInvariant());

        var sortWithTiebreaker = PagedSqlBuilder.EnsureTiebreaker(meta, query.Sort);

        var filterFragments = new List<SqlFragment>();
        var paramIndex = 0;
        if (PagedSqlBuilder.CompileFilters(query.Filter, baseClauses, meta) is { } filter)
        {
            filterFragments.Add(filter);
            paramIndex += filter.Parameters.Count;
        }

        SqlFragment? cursorPredicate = null;
        if (decoded is not null)
        {
            cursorPredicate = PagedSqlBuilder.BuildCursorPredicate(
                meta, sortWithTiebreaker, decoded, direction, paramIndex);
            paramIndex += cursorPredicate.Value.Parameters.Count;
        }

        var keyColsSelect = string.Join(", ", meta.Key.Select(k => meta.Dialect.QuoteIdentifier(k.ColumnName)));
        var sb = new StringBuilder();
        sb.Append("SELECT ").Append(keyColsSelect);
        sb.Append(" FROM ").Append(meta.QuotedTable);

        var where = new List<string>();
        foreach (var f in filterFragments) where.Add(f.Sql);
        if (cursorPredicate is { } cp) where.Add(cp.Sql);
        if (where.Count > 0) sb.Append(" WHERE ").Append(string.Join(" AND ", where));

        sb.Append(" ORDER BY ");
        for (int i = 0; i < sortWithTiebreaker.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var sortClause = sortWithTiebreaker[i];
            var col = meta.Dialect.QuoteIdentifier(meta.ColumnByPropertyName[sortClause.Field]);
            var baseDir = sortClause.Direction == SortDirection.Descending ? "DESC" : "ASC";
            var emitDir = direction == CursorDirection.Backward
                ? (baseDir == "DESC" ? "ASC" : "DESC")
                : baseDir;
            // Postgres's defaults, spelled out: the cursor predicate treats NULL as the largest value.
            sb.Append(col).Append(' ').Append(emitDir).Append(emitDir == "ASC" ? " NULLS LAST" : " NULLS FIRST");
        }
        sb.Append(' ').Append(meta.Dialect.PagingClause(limit + 1, 0));

        var allParams = new List<object?>();
        foreach (var f in filterFragments) allParams.AddRange(f.Parameters);
        if (cursorPredicate is { } cp2) allParams.AddRange(cp2.Parameters);

        var connection = await session.OpenConnectionAsync(ct);
        var commandText = sb.ToString();

        var rankedIds = await ExecuteIdReaderAsync<TKey>(
            connection, session.CurrentTransaction, "ferret.db.query.ids", commandText, allParams, meta.Key.Count, ct);
        var (page, fetchedExtra) = SplitExtraRow(rankedIds, limit);
        rankedIds = page;
        if (direction == CursorDirection.Backward) rankedIds.Reverse();

        if (rankedIds.Count == 0)
        {
            return new CursorResult<T>
            {
                Items = [],
                Limit = limit,
                NextCursor = null,
                PrevCursor = null,
                HasMore = false,
                HasPrev = false,
            };
        }

        var ordered = await HydrateOrderedAsync<T, TKey>(session, connection, meta, model, rankedIds, query.DisabledBaseFilters, ct);

        var sortFieldProps = sortWithTiebreaker
            .Take(query.Sort.Count)
            .Select(s => typeof(T).GetProperty(s.Field) ?? throw new InvalidOperationException(
                $"Sort field '{s.Field}' has no matching CLR property on '{typeof(T).Name}'."))
            .ToList();
        var keyProps = model.Key
            .Select(k => (typeof(T).GetProperty(k.PropertyName)!, k.ClrType))
            .ToList();

        string? nextCursor = null;
        string? prevCursor = null;
        if (ordered.Count > 0)
        {
            nextCursor = EncodeAnchor(ordered[^1], sortFieldProps, keyProps, expectedFp);
            prevCursor = EncodeAnchor(ordered[0], sortFieldProps, keyProps, expectedFp);
        }

        bool hasMore;
        bool hasPrev;
        if (direction == CursorDirection.Backward)
        {
            hasPrev = fetchedExtra;
            hasMore = decoded is not null;
        }
        else
        {
            hasMore = fetchedExtra;
            hasPrev = decoded is not null;
        }

        return new CursorResult<T>
        {
            Items = ordered,
            Limit = limit,
            NextCursor = nextCursor,
            PrevCursor = prevCursor,
            HasMore = hasMore,
            HasPrev = hasPrev,
        };
    }

    internal static (string? NextCursor, bool HasMore) ComputeNextSearchCursor(
        int offset, int limit, bool hasMore, int maxOffset, string fingerprint)
    {
        var nextOffset = offset + limit;
        if (!hasMore || nextOffset > maxOffset)
            return (null, false);
        var next = CursorToken.Encode(new CursorPayload { Version = 2, Offset = nextOffset, Fingerprint = fingerprint });
        return (next, true);
    }

    internal static string? FormatAnchor(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    internal static string EncodeAnchor<T>(
        T row,
        IReadOnlyList<PropertyInfo> sortFieldProps,
        IReadOnlyList<(PropertyInfo Prop, Type ClrType)> keyProps,
        string fingerprint)
        where T : class
    {
        var sortKeys = new List<string?>(sortFieldProps.Count);
        foreach (var p in sortFieldProps)
        {
            sortKeys.Add(FormatAnchor(p.GetValue(row)));
        }
        var parts = new (object value, Type type)[keyProps.Count];
        for (var i = 0; i < keyProps.Count; i++)
            parts[i] = (keyProps[i].Prop.GetValue(row)!, keyProps[i].ClrType);
        var payload = new CursorPayload
        {
            Version = 1,
            SortKeys = sortKeys,
            PrimaryKeys = [.. CursorPrimaryKey.Encode(parts)],
            Fingerprint = fingerprint,
        };
        return CursorToken.Encode(payload);
    }

    private async Task<OffsetResult<T>> ExecuteOffsetStandardAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int page, int limit, CancellationToken ct)
        where T : class where TKey : notnull
    {
        var filterFragments = new List<SqlFragment>();
        var paramIndex = 0;
        if (PagedSqlBuilder.CompileFilters(query.Filter, baseClauses, meta) is { } filter)
        {
            filterFragments.Add(filter);
            paramIndex += filter.Parameters.Count;
        }
        var sortFragments = query.Sort.Select(s => PagedSqlBuilder.CompileSort(s, meta)).ToList();

        var counted = query.RequestTotalCount;
        var idsAndCount = PagedSqlBuilder.BuildSelectIds(
            meta, filterFragments, sortFragments, offset: page * limit, fetch: limit + 1, candidateIds: null, includeCount: counted);

        var connection = await session.OpenConnectionAsync(ct);
        var (fetchedIds, totalCount) = await ExecuteIdsAndCountAsync<TKey>(
            connection, session.CurrentTransaction, "ferret.db.query.ids", idsAndCount.Sql, idsAndCount.Parameters, meta.Key.Count, counted, ct);
        var (rankedIds, hasMore) = SplitExtraRow(fetchedIds, limit);

        if (rankedIds.Count == 0)
        {
            return new OffsetResult<T>
            {
                Items = [],
                Limit = limit,
                Page = page,
                TotalCount = totalCount,
                HasMore = false,
                HasPrev = page > 0,
            };
        }

        var ordered = await HydrateOrderedAsync<T, TKey>(session, connection, meta, model, rankedIds, query.DisabledBaseFilters, ct);
        return new OffsetResult<T>
        {
            Items = ordered,
            Limit = limit,
            Page = page,
            TotalCount = totalCount,
            HasMore = hasMore,
            HasPrev = page > 0,
        };
    }

    /// <summary>Splits off the probe row fetched beyond <paramref name="limit"/>; its presence is HasMore.</summary>
    internal static (List<TKey> Page, bool HasMore) SplitExtraRow<TKey>(List<TKey> ids, int limit) =>
        ids.Count > limit ? (ids.GetRange(0, limit), true) : (ids, false);

    internal HybridConfig? ResolveHybrid(EntityModel model, SearchBackend? forced) =>
        model.HybridConfig is not null && forced is null ? model.HybridConfig : null;

    private ISearchBackend ResolveBackendByEnum(EntityModel model, SearchBackend backend)
    {
        var name = backend switch
        {
            SearchBackend.Trigram  => "trigram",
            SearchBackend.FullText => "fulltext",
            SearchBackend.Vector   => "vector",
            _ => throw new InvalidOperationException($"Backend {backend} is not supported in v1."),
        };
        return _backends.FirstOrDefault(b => b.Name == name)
            ?? throw new InvalidOperationException(
                $"Search backend '{name}' requested for entity '{model.TableName}' is not registered.");
    }

    /// <summary>Side-table schema: the configured <c>SidecarSchema</c>, else the entity's own schema.</summary>
    private static string? SidecarSchemaOf(string? configured, EntityModel model) => configured ?? model.Schema;

    internal ISearchBackend ResolveBackend(EntityModel model)
    {
        var backends = model.SearchableProperties.Select(p => p.Backend).Distinct().ToList();
        if (backends.Count == 0)
            throw new InvalidOperationException("Search invoked on an entity with no [Searchable] properties.");

        if (backends.Count == 1)
        {
            var name = backends[0] switch
            {
                SearchBackend.Trigram  => "trigram",
                SearchBackend.FullText => "fulltext",
                SearchBackend.Vector   => "vector",
                _ => throw new InvalidOperationException($"Backend {backends[0]} is not supported in v1."),
            };
            return _backends.FirstOrDefault(b => b.Name == name)
                ?? throw new InvalidOperationException(
                    $"Search backend '{name}' required by entity '{model.TableName}' is not registered.");
        }

        // Multi-backend on one entity: pick the one flagged AsPrimary.
        var primaries = _backends.OfType<IAsPrimaryAware>().Where(b => b.IsPrimary).ToList();
        if (primaries.Count != 1)
            throw new InvalidOperationException(
                $"Entity '{model.TableName}' has multiple backends; exactly one must be configured with AsPrimary().");

        return (ISearchBackend)primaries[0];
    }

    /// <summary>
    /// Restricts searchable properties to the requested fields. A field matches a property by
    /// column name or CLR property name (case-insensitive) at any join depth, or by the
    /// qualified <c>table.column</c> form for joined properties. Names are checked up front by
    /// <see cref="ValidateSearchFields"/>, so every name here matches something.
    /// </summary>
    private static IReadOnlyList<SearchablePropertyInfo> FilterBySearchFields(
        IReadOnlyList<SearchablePropertyInfo> properties, IReadOnlyList<string> searchFields)
    {
        if (searchFields.Count == 0) return properties;

        return properties.Where(p => searchFields.Any(f => MatchesSearchField(p, f))).ToList();
    }

    private static bool MatchesSearchField(SearchablePropertyInfo p, string f)
    {
        var dot = f.IndexOf('.');
        if (dot > 0)
        {
            return !p.JoinPath.IsDirect
                && string.Equals(p.OwnerTableName, f[..dot], StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.ColumnName, f[(dot + 1)..], StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(p.ColumnName, f, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Property.Name, f, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A search field that names no searchable property is a caller fault (400), whichever backend
    /// serves the search: a typo must not silently narrow the search to nothing.
    /// </summary>
    private static void ValidateSearchFields(EntityModel model, IReadOnlyList<string> searchFields)
    {
        foreach (var f in searchFields)
            if (!model.SearchableProperties.Any(p => MatchesSearchField(p, f)))
                throw new FerretQueryException(new FerretFault("fields", f, FerretFaultKind.NotSearchable, f, "not searchable"));
    }

    private static SearchSqlFragment BuildSearchFragment(
        ISearchBackend backend, EntityModel model, ISqlDialect dialect, string term,
        float[]? searchVector, int limit, int offset, bool hasCandidateIds,
        EntityMetadata meta, IReadOnlyList<string>? candidateKeyParameterNames,
        string? resolvedVectorColumn, IReadOnlyList<string> searchFields,
        SqlFragment? candidatePredicate, bool includeCount, string? sortSql, int sortWindow, bool vectorKeyTiebreak = false)
    {
        var keyColumns = meta.IsComposite ? meta.Key.Select(k => k.ColumnName).ToList() : null;
        var predicateSql = candidatePredicate?.Sql;

        if (backend is FullTextSearchBackend ft)
        {
            return ft.BuildRanking(new FullTextSqlContext
            {
                SourceTable = model.TableName,
                QuotedSourceTable = model.QuotedTable(dialect),
                IdColumn = model.KeyColumnName,
                SearchTerm = term,
                Groups = model.FullTextGroups,
                Limit = limit,
                Offset = offset,
                SidecarSchema = SidecarSchemaOf(ft.SidecarSchema, model),
                CandidateIdsParameterName = hasCandidateIds ? "@candidate_ids" : null,
                KeyColumns = keyColumns,
                CandidateKeyParameterNames = hasCandidateIds ? candidateKeyParameterNames : null,
                CandidatePredicateSql = predicateSql,
                IncludeTotalCount = includeCount,
                SortSql = sortSql,
            });
        }

        if (backend is VectorSearchBackend vb)
        {
            return vb.BuildRanking(new VectorSqlContext
            {
                SidecarTable = VectorSidecarNaming.TableName(model.TableName, vb.Options),
                SidecarSchema = SidecarSchemaOf(vb.SidecarSchema, model),
                GroupColumn = resolvedVectorColumn!,
                IdColumn = model.KeyColumnName,
                KeyColumns = keyColumns,
                Limit = limit,
                Offset = offset,
                QueryVectorParameterName = "@qvec",
                EfSearch = vb.Options.EfSearch,
                CandidateIdsParameterName = hasCandidateIds ? "@candidate_ids" : null,
                CandidateKeyParameterNames = hasCandidateIds ? candidateKeyParameterNames : null,
                CandidatePredicateSql = predicateSql,
                QuotedBaseTable = predicateSql is not null || sortSql is not null ? model.QuotedTable(dialect) : null,
                KeyTiebreak = vectorKeyTiebreak,
                SortSql = sortSql,
                SortWindow = sortWindow,
            });
        }

        // Field restriction applies to property-level backends only; full-text groups and
        // vector sidecars aggregate at index time and cannot filter per source field.
        var ctx = new SearchContext
        {
            Properties = FilterBySearchFields(model.SearchableProperties, searchFields),
            SearchTerm = term,
            IdColumn = model.KeyColumnName,
            QuotedTable = model.QuotedTable(dialect),
            HasCandidateIds = hasCandidateIds,
            KeyColumns = keyColumns,
            CandidateKeyParameterNames = hasCandidateIds ? candidateKeyParameterNames : null,
            Limit = limit,
            Offset = offset,
            CandidatePredicateSql = predicateSql,
            IncludeTotalCount = includeCount,
        };
        return backend is TrigramSearchBackend tg ? tg.BuildRankingQuery(ctx, sortSql) : backend.BuildRankingQuery(ctx);
    }

    private async Task<string> ResolveActiveVectorColumnAsync(
        NpgsqlConnection connection, DbTransaction? transaction, EntityModel model, VectorGroup group,
        VectorSearchBackend vb, CancellationToken ct)
    {
        var entity = ReindexJobIdentity.For(model.Schema, model.TableName);
        var provider = vb.EmbeddingProvider;
        VectorVersionRegistry.EnsureConfigDims(provider.Dimensions, group.Dimensions, entity, group.Name);
        var active = await VectorVersionRegistry.GetActiveAsync(connection, _options.FerretSchema, entity, group.Name, transaction, ct)
            // ponytail: pre-0.3.0 registry rows carry the bare table name; drop after 1.0
            ?? await VectorVersionRegistry.GetActiveAsync(connection, _options.FerretSchema, model.TableName, group.Name, transaction, ct);
        VectorVersionRegistry.EnsureMatch(active, entity, group.Name, provider.ModelId, provider.Dimensions);
        return active!.ColumnName;
    }

    private async Task<string> GetActiveVectorColumnAsync(
        NpgsqlConnection connection, DbTransaction? transaction, EntityModel model, VectorGroup group,
        VectorSearchBackend vb, CancellationToken ct)
    {
        var key = (ReindexJobIdentity.For(model.Schema, model.TableName), group.Name);
        if (_activeVectorColumns.TryGetValue(key, out var cached))
            return cached;

        var column = await ResolveActiveVectorColumnAsync(connection, transaction, model, group, vb, ct);
        _activeVectorColumns.TryAdd(key, column);
        return column;
    }

    /// <summary>Per-arm candidate depth for a hybrid page: <c>(offset + fetch) * candidateDepth</c>, clamped so a huge offset cannot overflow.</summary>
    internal static int HybridDepth(int offset, int fetch, int candidateDepth) =>
        (int)Math.Min(((long)offset + fetch) * candidateDepth, int.MaxValue);

    private (SearchSqlFragment Fragment, bool VectorParticipates) BuildHybridFragment(
        EntityModel model, HybridConfig config, HybridOptions opts, ISqlDialect dialect,
        string term, int fetch, int offset, EntityMetadata meta, string? resolvedVectorColumn,
        SqlFragment? predicate, SqlFragment? scope, string? sortSql = null, bool emitRank = false)
    {
        var keyColumns = meta.IsComposite
            ? meta.Key.Select(k => k.ColumnName).ToList()
            : new List<string> { model.KeyColumnName };

        // A sorted search fuses a fixed window, the same per-arm depth an unsorted first page of
        // SortedSearchCandidateLimit rows uses, so the window does not move with the page.
        var depth = sortSql is null
            ? HybridDepth(offset, fetch, opts.CandidateDepth)
            : HybridDepth(0, _options.SortedSearchCandidateLimit, opts.CandidateDepth);

        var vectorParticipates = false;
        var fragments = new List<HybridBackendFragment>(config.Backends.Count);

        for (var i = 0; i < config.Backends.Count; i++)
        {
            var bc = config.Backends[i];

            // Effective weight: NaN means inherit the global default.
            var weight = double.IsNaN(bc.Weight) ? opts.DefaultWeight : bc.Weight;

            // Effective confidence threshold: NaN means inherit the global default.
            double? threshold = double.IsNaN(bc.ConfidenceThreshold)
                ? opts.DefaultConfidenceThreshold
                : bc.ConfidenceThreshold;

            var cteName = bc.Backend switch
            {
                SearchBackend.Trigram  => "trgm_c",
                SearchBackend.FullText => "ft_c",
                SearchBackend.Vector   => "vec_c",
                _ => throw new InvalidOperationException($"Backend {bc.Backend} is not supported in hybrid search."),
            };

            var req = new RankedCandidateRequest
            {
                SourceTable = model.TableName,
                SidecarSchema = model.Schema,
                KeyColumns = keyColumns,
                SearchTerm = term,
                Depth = depth,
                ConfidenceThreshold = threshold,
                CteName = cteName,
                QueryVectorParameterName = bc.Backend == SearchBackend.Vector ? "@qvec" : null,
            };

            SearchSqlFragment body;
            switch (bc.Backend)
            {
                case SearchBackend.FullText:
                {
                    var ft = (FullTextSearchBackend)ResolveBackendByEnum(model, SearchBackend.FullText);
                    var ftSchema = SidecarSchemaOf(ft.SidecarSchema, model);
                    var ftCtx = new FullTextSqlContext
                    {
                        SourceTable = model.TableName,
                        QuotedSourceTable = model.QuotedTable(dialect),
                        IdColumn = model.KeyColumnName,
                        SearchTerm = term,
                        Groups = model.FullTextGroups,
                        Limit = fetch,
                        Offset = offset,
                        SidecarSchema = ftSchema,
                        KeyColumns = meta.IsComposite ? keyColumns : null,
                        CandidatePredicateSql = scope?.Sql,
                    };
                    body = ft.BuildRankedCandidate(req with { SidecarSchema = ftSchema }, ftCtx);
                    break;
                }
                case SearchBackend.Vector:
                {
                    vectorParticipates = true;
                    var vb = (VectorSearchBackend)ResolveBackendByEnum(model, SearchBackend.Vector);
                    var sidecarTable = VectorSidecarNaming.TableName(model.TableName, vb.Options);
                    var groupColumn = resolvedVectorColumn!;
                    body = vb.BuildRankedCandidate(
                        req with
                        {
                            SidecarSchema = SidecarSchemaOf(vb.SidecarSchema, model),
                            ScopePredicateSql = scope?.Sql,
                            QuotedSourceTable = model.QuotedTable(dialect),
                        },
                        sidecarTable, groupColumn);
                    break;
                }
                case SearchBackend.Trigram:
                {
                    var tg = (TrigramSearchBackend)ResolveBackendByEnum(model, SearchBackend.Trigram);
                    var sctx = new SearchContext
                    {
                        Properties = model.SearchableProperties,
                        SearchTerm = term,
                        IdColumn = model.KeyColumnName,
                        QuotedTable = model.QuotedTable(dialect),
                        HasCandidateIds = false,
                        KeyColumns = meta.IsComposite ? keyColumns : null,
                        CandidatePredicateSql = predicate?.Sql,
                    };
                    body = tg.BuildRankedCandidate(req, sctx);
                    break;
                }
                default:
                    throw new InvalidOperationException($"Backend {bc.Backend} is not supported in hybrid search.");
            }

            fragments.Add(new HybridBackendFragment
            {
                CteName = cteName,
                Body = body,
                Weight = weight,
                CteKeyColumns = bc.Backend == SearchBackend.FullText && !meta.IsComposite ? ["id"] : null,
            });
        }

        var hybridCtx = new HybridSqlContext
        {
            KeyColumns = keyColumns,
            Limit = fetch,
            Offset = offset,
            RrfK = opts.RrfK,
            EmitRank = emitRank,
            Backends = fragments,
            SortSql = sortSql,
            SortWindow = _options.SortedSearchCandidateLimit,
            QuotedSourceTable = model.QuotedTable(dialect),
        };

        var fragment = new HybridSqlBuilder(dialect).Build(hybridCtx);
        return (fragment, vectorParticipates);
    }

    private static Array[] BuildCandidateKeyArrays<TKey>(EntityMetadata meta, List<TKey> candidateKeys)
        where TKey : notnull
    {
        var arrays = new Array[meta.Key.Count];
        for (var col = 0; col < meta.Key.Count; col++)
        {
            var typed = Array.CreateInstance(meta.Key[col].ClrType, candidateKeys.Count);
            for (var row = 0; row < candidateKeys.Count; row++)
            {
                var parts = (object[])(object)candidateKeys[row]!;
                typed.SetValue(parts[col], row);
            }
            arrays[col] = typed;
        }
        return arrays;
    }

    /// <summary>
    /// The base-filter clauses for <paramref name="model"/>, minus <paramref name="disabled"/>.
    /// They are trusted (no <c>[Filterable]</c> check) but must name a mapped property.
    /// </summary>
    private IReadOnlyList<FilterClause> ResolveBaseClauses(EntityModel model, IReadOnlyCollection<string> disabled)
    {
        var clauses = new List<FilterClause>();
        foreach (var filter in _baseFilters.Resolve(model.ClrType, disabled))
        {
            foreach (var clause in filter.Clauses)
            {
                if (!model.ColumnByPropertyName.ContainsKey(clause.Field))
                    throw new InvalidOperationException(
                        $"Base filter '{filter.Name}' on '{model.TableName}' names unknown property '{clause.Field}'.");
                clauses.Add(clause);
            }
        }
        return clauses;
    }

    /// <summary>
    /// The source-table restriction for a search. <c>predicate</c> is the compiled filters
    /// (<c>null</c> when there are none). <c>scope</c> is what side-table backends join through:
    /// the predicate, else <c>TRUE</c> under <see cref="SourceScoping.Always"/> so the source
    /// table (and its RLS policies) still bounds the candidates, else <c>null</c>.
    /// </summary>
    private (SqlFragment? Predicate, SqlFragment? Scope) BuildScope(
        IReadOnlyList<FilterClause> filters, IReadOnlyList<FilterClause> trusted, EntityMetadata meta,
        string alias, string paramPrefix, int parameterIndex, bool fromWire = true)
    {
        var predicate = PagedSqlBuilder.CompileFilters(filters, trusted, meta, parameterIndex, alias, paramPrefix, fromWire);
        var scope = predicate ?? (_options.SourceScoping == SourceScoping.Always ? new SqlFragment(PagedSqlBuilder.UnfilteredScope, []) : null);
        return (predicate, scope);
    }

    private Task<OffsetResult<T>> ExecuteOffsetSearchAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int page, int limit, CancellationToken ct)
        where T : class where TKey : notnull =>
        ExecuteOffsetSearchCoreAsync<T, TKey>(session, model, meta, query, baseClauses, page * limit, limit, ct);

    private async Task<OffsetResult<T>> ExecuteOffsetSearchCoreAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int offset, int limit, CancellationToken ct)
        where T : class where TKey : notnull
    {
        var page = limit > 0 ? offset / limit : 0;

        // An explicit sort wins over rank (issue #31). Compiled before any round trip, through
        // the same CompileSort as browse ([Sortable] check, wire-name errors), against the source
        // table aliased "e" that every builder joins for the sort values.
        var sortSql = query.Sort.Count == 0
            ? null
            : string.Join(", ", query.Sort.Select(s => PagedSqlBuilder.CompileSort(s, meta, "e").Sql));

        if (ResolveHybrid(model, query.Backend) is { } hybridConfig)
            return await ExecuteOffsetHybridCoreAsync<T, TKey>(
                session, model, meta, hybridConfig, query, baseClauses, offset, limit, sortSql, ct);

        var backend = query.Backend is { } forced
            ? ResolveBackendByEnum(model, forced)
            : ResolveBackend(model);

        using var backendActivity = FerretDiagnostics.ActivitySource.StartActivity("ferret.search.candidates", ActivityKind.Client);
        backendActivity?.SetTag(Tags.Backend, backend.Name);
        backendActivity?.SetTag(Tags.Entity, meta.TableName);

        var connection = await session.OpenConnectionAsync(ct);

        var candidateKeys = query.CandidateKeys?.ToList();
        var counted = query.RequestTotalCount && backend is not VectorSearchBackend;
        int? sortWindow = sortSql is null ? null : _options.SortedSearchCandidateLimit;

        // Filter pushdown: compile Filter into a parameterised predicate (aliased against the
        // base table as "e") and pass it through to the backend's candidates CTE instead of
        // materialising matching keys with a separate round trip and shipping them back as an
        // array. "f" is a dedicated parameter prefix so filter params cannot collide with a
        // backend's own named params (@qvec, @candidate_ids, trigram's per-field @p{n}, ...).
        // Side-table backends (full-text, vector) take the scope so the source table's RLS
        // bounds them; trigram already reads the source table and takes the bare predicate.
        var (predicate, scope) = BuildScope(query.Filter, baseClauses, meta, "e", "f", 0);
        var candidatePredicate = backend is FullTextSearchBackend or VectorSearchBackend ? scope : predicate;
        if (predicate is not null) backendActivity?.SetTag(Tags.FilterCount, query.Filter.Count + baseClauses.Count);

        if (candidateKeys is { Count: 0 })
        {
            return new OffsetResult<T>
            {
                Items = [],
                Limit = limit,
                Page = page,
                TotalCount = counted ? 0 : null,
                HasMore = false,
                HasPrev = page > 0,
            };
        }

        var candidateKeyParameterNames = meta.IsComposite
            ? Enumerable.Range(0, meta.Key.Count).Select(i => $"@candidate_k{i}").ToList()
            : null;

        var vectorBackend = backend as VectorSearchBackend;
        var searchVector = vectorBackend is not null
            ? await vectorBackend.ResolveQueryVectorAsync(query.Search!.Trim(), ct)
            : null;

        string? resolvedVectorColumn = null;
        if (vectorBackend is not null)
            resolvedVectorColumn = await GetActiveVectorColumnAsync(
                (NpgsqlConnection)connection, session.CurrentTransaction, model, model.VectorGroups[0] /* single-group v1 */, vectorBackend, ct);

        SearchSqlFragment Build(bool vectorKeyTiebreak) => BuildSearchFragment(
            backend, model, session.Dialect, query.Search!.Trim(),
            searchVector, limit + 1, offset, candidateKeys is not null,
            meta, candidateKeyParameterNames, resolvedVectorColumn, query.SearchFields,
            candidatePredicate, counted, sortSql, _options.SortedSearchCandidateLimit, vectorKeyTiebreak);
        var fragment = Build(vectorKeyTiebreak: false);

        var executionParams = fragment.Parameters.ToList();
        if (vectorBackend is not null && searchVector is not null)
            executionParams.Add(new KeyValuePair<string, object?>("qvec", FormatVector(searchVector)));
        if (candidatePredicate is { } cp)
        {
            for (var i = 0; i < cp.Parameters.Count; i++)
                executionParams.Add(new KeyValuePair<string, object?>($"f{i}", cp.Parameters[i]));
        }
        if (candidateKeys is not null)
        {
            if (meta.IsComposite)
            {
                var arrays = BuildCandidateKeyArrays(meta, candidateKeys);
                for (var i = 0; i < arrays.Length; i++)
                    executionParams.Add(new KeyValuePair<string, object?>(candidateKeyParameterNames![i], arrays[i]));
            }
            else
            {
                executionParams.Add(new KeyValuePair<string, object?>("@candidate_ids", candidateKeys.ToArray()));
            }
        }

        // Selectivity-based routing (docs/vector-filtering.md): HNSW is approximate and
        // cannot see a WHERE clause, so a selective filter combined with the index silently
        // returns a short page. When a scope is present (every search under the default
        // SourceScoping.Always), decide whether to run the ranking query as an exact scan
        // (index disabled) or through the index with iterative_scan.
        List<TKey> rankedIds;
        int? totalCount = null; // set only when the ranking query read a count; never for vector
        if (vectorBackend is not null && candidatePredicate is { } predicateForRouting)
        {
            // The exact scan gets the distance-then-key window (ties page deterministically); the
            // index path keeps the distance-only window HNSW can serve.
            rankedIds = await ExecuteVectorFilteredRankingAsync<TKey>(
                connection, session.CurrentTransaction, vectorBackend, model, session.Dialect, predicateForRouting,
                fragment.Sql, Build(vectorKeyTiebreak: true).Sql, executionParams, meta,
                EfSearchForPage(vectorBackend.Options.EfSearch, offset, limit + 1, sortWindow), ct);
        }
        else
        {
            (rankedIds, totalCount) = await ExecuteIdsAndCountNamedAsync<TKey>(
                connection, session.CurrentTransaction, "ferret.db.query.search", fragment.Sql, executionParams, meta.Key.Count, readCount: counted, ct,
                efSearch: vectorBackend is null ? null : EfSearchForPage(vectorBackend.Options.EfSearch, offset, limit + 1, sortWindow));
        }
        var (pageIds, hasMore) = SplitExtraRow(rankedIds, limit);
        backendActivity?.SetTag(Tags.RowCount, pageIds.Count);

        if (pageIds.Count == 0)
        {
            return new OffsetResult<T>
            {
                Items = [],
                Limit = limit,
                Page = page,
                TotalCount = counted ? totalCount ?? 0 : null,
                HasMore = false,
                HasPrev = page > 0,
            };
        }

        var ordered = await HydrateOrderedAsync<T, TKey>(session, connection, meta, model, pageIds, query.DisabledBaseFilters, ct);
        return new OffsetResult<T>
        {
            Items = ordered,
            Limit = limit,
            Page = page,
            TotalCount = counted ? totalCount : null,
            HasMore = hasMore,
            HasPrev = page > 0,
        };
    }

    /// <summary>
    /// Routes a filtered vector ranking query to either the exact-scan path (HNSW index
    /// disabled, correct by construction) or the HNSW index path (with iterative_scan, when
    /// configured) per <see cref="VectorFilterStrategy"/>. See docs/vector-filtering.md.
    /// </summary>
    private async Task<List<TKey>> ExecuteVectorFilteredRankingAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, VectorSearchBackend vectorBackend, EntityModel model, ISqlDialect dialect,
        SqlFragment candidatePredicate, string indexSql, string exactSql, List<KeyValuePair<string, object?>> executionParams,
        EntityMetadata meta, int efSearch, CancellationToken ct)
        where TKey : notnull
    {
        var opts = vectorBackend.Options;
        var useExactScan = opts.FilterStrategy switch
        {
            VectorFilterStrategy.AlwaysExact => true,
            VectorFilterStrategy.AlwaysIndex => false,
            // Auto: estimate the filtered cardinality via the planner (never a real count —
            // see docs/vector-filtering.md) and route on ExactScanThreshold.
            _ => await EstimateFilterRowsAsync(connection, transaction, model, dialect, candidatePredicate, ct)
                 <= opts.ExactScanThreshold,
        };

        if (useExactScan)
        {
            var (ids, _, timedOut) = await ExecuteExactScanAsync<TKey>(
                connection, transaction, "ferret.db.query.search", exactSql, executionParams, meta.Key.Count, readCount: false, ct,
                ExactScanStatementTimeoutMs);
            if (!timedOut)
                return ids;

            // MaxExactScanRows safety valve fired: the estimate said "small enough" but the
            // real filtered set is pathologically large (measured up to 144x under-estimate
            // with stale statistics). Fall back to the index path.
            _logger.LogWarning(
                "Ferret vector exact scan for '{Table}' exceeded its time budget (MaxExactScanRows={MaxExactScanRows}); " +
                "falling back to the HNSW index path.", model.TableName, opts.MaxExactScanRows);
        }

        var (indexIds, _) = await ExecuteIdsAndCountNamedAsync<TKey>(
            connection, transaction, "ferret.db.query.search", indexSql, executionParams, meta.Key.Count, readCount: false, ct,
            efSearch: efSearch,
            vectorSettings: new VectorSessionSettings(DisableIndexScan: false, opts.IterativeScan, opts.MaxScanTuples));
        return indexIds;
    }

    /// <summary>pgvector's upper bound for <c>hnsw.ef_search</c>.</summary>
    internal const int MaxEfSearch = 1000;

    /// <summary>
    /// <c>hnsw.ef_search</c> must cover the whole window the query reads (<c>offset + fetch</c>),
    /// or deep pages come back short; capped at pgvector's maximum so a deep page cannot make
    /// <c>SET LOCAL</c> fail.
    /// </summary>
    internal static int EfSearchFor(int efSearch, int offset, int fetch) =>
        Math.Min(Math.Max(efSearch, offset + fetch), MaxEfSearch);

    /// <summary>
    /// <c>hnsw.ef_search</c> for one search page. A sorted search reads a fixed window of
    /// <paramref name="sortWindow"/> rows whatever the page, so ef_search covers that window:
    /// sized by the page instead, it would grow page by page and, with iterative scan off (the
    /// index then returns at most ef_search rows), move the window, skipping or repeating rows.
    /// </summary>
    internal static int EfSearchForPage(int efSearch, int offset, int fetch, int? sortWindow) =>
        sortWindow is { } window ? EfSearchFor(efSearch, 0, window) : EfSearchFor(efSearch, offset, fetch);

    /// <summary>
    /// Estimates how many base-table rows survive <paramref name="candidatePredicate"/> using
    /// the planner's row estimate (<c>EXPLAIN (FORMAT JSON)</c>, reading <c>Plan Rows</c>) —
    /// never a real <c>count(*)</c>, which is exact but degrades with table size on an
    /// unindexed filter (measured ~18ms vs ~0.5ms; see docs/vector-filtering.md). This is a
    /// routing hint only: never reported to the caller or used to size a buffer.
    /// </summary>
    private static async Task<long> EstimateFilterRowsAsync(
        DbConnection connection, DbTransaction? transaction, EntityModel model, ISqlDialect dialect,
        SqlFragment candidatePredicate, CancellationToken ct)
    {
        var explainSql =
            $"EXPLAIN (FORMAT JSON) SELECT 1 FROM {model.QuotedTable(dialect)} e WHERE {candidatePredicate.Sql}";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = explainSql;
        for (var i = 0; i < candidatePredicate.Parameters.Count; i++)
            command.AddParameter($"f{i}", candidatePredicate.Parameters[i]);

        var json = (string)(await command.ExecuteScalarAsync(ct))!;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement[0].GetProperty("Plan").GetProperty("Plan Rows").GetInt64();
    }

    private async Task<OffsetResult<T>> ExecuteOffsetHybridCoreAsync<T, TKey>(
        IFerretSession session, EntityModel model, EntityMetadata meta, HybridConfig config,
        PagedQuery<T, TKey> query, IReadOnlyList<FilterClause> baseClauses, int offset, int limit, string? sortSql,
        CancellationToken ct)
        where T : class where TKey : notnull
    {
        var page = limit > 0 ? offset / limit : 0;
        var fetch = limit + 1; // one extra row tells HasMore; hybrid never counts
        int? sortWindow = sortSql is null ? null : _options.SortedSearchCandidateLimit;

        var opts = _hybridOptions
            ?? throw new InvalidOperationException(
                "Hybrid entity searched but UseHybridSearch() was not called.");

        using var backendActivity = FerretDiagnostics.ActivitySource.StartActivity("ferret.search.candidates", ActivityKind.Client);
        backendActivity?.SetTag(Tags.Backend, "hybrid");
        backendActivity?.SetTag(Tags.Entity, meta.TableName);

        var connection = await session.OpenConnectionAsync(ct);
        var term = query.Search!.Trim();

        string? resolvedVectorColumn = null;
        if (config.Backends.Any(b => b.Backend == SearchBackend.Vector))
        {
            var vb = (VectorSearchBackend)ResolveBackendByEnum(model, SearchBackend.Vector);
            resolvedVectorColumn = await GetActiveVectorColumnAsync(
                (NpgsqlConnection)connection, session.CurrentTransaction, model, model.VectorGroups[0] /* single-group v1 */, vb, ct);
        }

        // Same scope rule as single-backend search: side-table arms (full-text, vector) take the
        // scope, trigram (already reading the source table) the bare predicate. Every arm is
        // restricted before its own top-k, so fusion only ever sees in-scope candidates.
        var (predicate, scope) = BuildScope(query.Filter, baseClauses, meta, "e", "f", 0);
        if (predicate is not null) backendActivity?.SetTag(Tags.FilterCount, query.Filter.Count + baseClauses.Count);

        var (fragment, vectorParticipates) = BuildHybridFragment(
            model, config, opts, session.Dialect, term, fetch, offset, meta, resolvedVectorColumn, predicate, scope, sortSql);

        var executionParams = fragment.Parameters.ToList();
        if (scope is { } sc)
        {
            for (var i = 0; i < sc.Parameters.Count; i++)
                executionParams.Add(new KeyValuePair<string, object?>($"f{i}", sc.Parameters[i]));
        }
        VectorSearchBackend? vectorBackend = null;
        if (vectorParticipates)
        {
            vectorBackend = (VectorSearchBackend)ResolveBackendByEnum(model, SearchBackend.Vector);
            var searchVector = await vectorBackend.ResolveQueryVectorAsync(term, ct);
            if (searchVector is not null)
                executionParams.Add(new KeyValuePair<string, object?>("qvec", FormatVector(searchVector)));
        }

        // A scoped vector arm routes like single-backend vector search (exact scan vs HNSW);
        // both routes size ef_search with EfSearchForPage, so one rule covers scoped and unscoped.
        List<TKey> fetchedIds;
        if (vectorParticipates && scope is { } routingScope)
        {
            fetchedIds = await ExecuteVectorFilteredRankingAsync<TKey>(
                connection, session.CurrentTransaction, vectorBackend!, model, session.Dialect, routingScope,
                fragment.Sql, fragment.Sql, executionParams, meta,
                EfSearchForPage(vectorBackend!.Options.EfSearch, offset, fetch, sortWindow), ct);
        }
        else
        {
            (fetchedIds, _) = await ExecuteIdsAndCountNamedAsync<TKey>(
                connection, session.CurrentTransaction, "ferret.db.query.search", fragment.Sql, executionParams, meta.Key.Count, readCount: false, ct,
                efSearch: vectorParticipates ? EfSearchForPage(vectorBackend!.Options.EfSearch, offset, fetch, sortWindow) : null);
        }
        var (rankedIds, hasMore) = SplitExtraRow(fetchedIds, limit);
        backendActivity?.SetTag(Tags.RowCount, rankedIds.Count);

        if (rankedIds.Count == 0)
        {
            return new OffsetResult<T>
            {
                Items = [],
                Limit = limit,
                Page = page,
                TotalCount = null,
                HasMore = false,
                HasPrev = page > 0,
            };
        }

        var ordered = await HydrateOrderedAsync<T, TKey>(session, connection, meta, model, rankedIds, query.DisabledBaseFilters, ct);
        return new OffsetResult<T>
        {
            Items = ordered,
            Limit = limit,
            Page = page,
            TotalCount = null,
            HasMore = hasMore,
            HasPrev = page > 0,
        };
    }

    /// <summary>Compiles each server-supplied authoritative clause once so a misconfigured one fails fast (500).</summary>
    private static void ValidateAuthoritativeFilters<T, TKey>(PagedQuery<T, TKey> query, EntityMetadata meta)
        where T : class
        where TKey : notnull
    {
        // Server-supplied and trusted like base filters: any mapped property, any operator.
        // A bad clause is misconfiguration (500), not a wire fault.
        foreach (var clause in query.AuthoritativeFilter)
        {
            if (!meta.ColumnByPropertyName.ContainsKey(clause.Field))
                throw new InvalidOperationException(
                    $"Authoritative filter on '{meta.TableName}' names unknown property '{clause.Field}'.");
            PagedSqlBuilder.CompileFilter(clause, meta, 0, trusted: true);
        }
    }

    /// <summary>
    /// Drops every caller clause on a field the server enforces, once, at the entry point.
    /// Authoritative clauses REPLACE any caller clause on the same field: a caller-supplied
    /// tenant filter must not survive alongside the server's, or it could widen the result set.
    /// The authoritative clauses themselves stay out of <c>Filter</c>: they travel with the
    /// base-filter clauses (<see cref="ResolveServerClauses{T,TKey}"/>), compiled trusted.
    /// </summary>
    internal static PagedQuery<T, TKey> ApplyAuthoritativeFilters<T, TKey>(PagedQuery<T, TKey> query)
        where T : class
        where TKey : notnull
    {
        if (query.AuthoritativeFilter.Count == 0) return query;

        var enforced = query.AuthoritativeFilter
            .Select(f => f.Field)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return query with { Filter = query.Filter.Where(f => !enforced.Contains(f.Field)).ToList() };
    }

    /// <summary>
    /// The server's clauses for this query: authoritative filters, then base filters. Every path
    /// (SQL, counts, source scope, cursor fingerprint) takes them as one trusted list. Keep the
    /// order: the cursor fingerprint hashes [caller, authoritative, base] as it did before
    /// authoritative clauses were carried separately, so existing cursors stay valid.
    /// </summary>
    private IReadOnlyList<FilterClause> ResolveServerClauses<T, TKey>(EntityModel model, PagedQuery<T, TKey> query)
        where T : class
        where TKey : notnull =>
        [.. query.AuthoritativeFilter, .. ResolveBaseClauses(model, query.DisabledBaseFilters)];

    private async Task<List<TKey>> ExecuteIdReaderAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, string activityName, string sql,
        IReadOnlyList<object?> parameters, int keyCount, CancellationToken ct)
        where TKey : notnull
    {
        using var activity = FerretDiagnostics.ActivitySource.StartActivity(activityName, ActivityKind.Client);
        activity?.SetTag(Tags.DbSystem, "postgresql");
        if (_options.LogStatements) activity?.SetTag(Tags.DbStatement, sql);
        LogStatementDebug(sql);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < parameters.Count; i++)
            command.AddParameter($"@p{i}", parameters[i]);

        var ids = new List<TKey>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                ids.Add(ReadKey<TKey>(reader, keyCount));
        }
        catch (PostgresException pgEx) when (IsMissingExtensionError(pgEx))
        {
            throw MissingExtensionException(pgEx);
        }
        activity?.SetTag(Tags.RowCount, ids.Count);
        return ids;
    }

    private async Task<(List<TKey> Ids, int? TotalCount)> ExecuteIdsAndCountAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, string activityName, string sql,
        IReadOnlyList<object?> parameters, int keyCount, bool readCount, CancellationToken ct)
        where TKey : notnull
    {
        using var activity = FerretDiagnostics.ActivitySource.StartActivity(activityName, ActivityKind.Client);
        activity?.SetTag(Tags.DbSystem, "postgresql");
        if (_options.LogStatements) activity?.SetTag(Tags.DbStatement, sql);
        LogStatementDebug(sql);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < parameters.Count; i++)
            command.AddParameter($"@p{i}", parameters[i]);

        var ids = new List<TKey>();
        int? total = readCount ? 0 : null;
        var countColumn = keyCount;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ids.Add(ReadKey<TKey>(reader, keyCount));
                if (readCount && total == 0) total = reader.GetInt32(countColumn);
            }
        }
        catch (PostgresException pgEx) when (IsMissingExtensionError(pgEx))
        {
            throw MissingExtensionException(pgEx);
        }
        activity?.SetTag(Tags.RowCount, ids.Count);
        if (total is { } t) activity?.SetTag(Tags.TotalCount, t);
        return (ids, total);
    }

    private async Task<(List<TKey> Ids, int? TotalCount)> ExecuteIdsAndCountNamedAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, string activityName, string sql,
        IReadOnlyList<KeyValuePair<string, object?>> parameters, int keyCount, bool readCount, CancellationToken ct,
        int? efSearch = null, VectorSessionSettings? vectorSettings = null)
        where TKey : notnull
        => await ExecuteIdsAndCountNamedCoreAsync<TKey>(
            connection, transaction, activityName, sql, parameters, keyCount, readCount, ct, efSearch, vectorSettings, statementTimeoutMs: null);

    /// <summary>
    /// Runs the ranking query with the HNSW index disabled for this transaction (exact-scan
    /// filter path), bounded by <paramref name="statementTimeoutMs"/> as a safety valve for a
    /// badly wrong cardinality estimate. On a statement-timeout cancellation the transaction is
    /// rolled back and <c>TimedOut</c> is <c>true</c> so the caller can fall back to the index
    /// path, rather than pre-counting or probing the filtered set on every query (measured
    /// slower than just running the scan; see docs/vector-filtering.md).
    /// </summary>
    private async Task<(List<TKey> Ids, int? TotalCount, bool TimedOut)> ExecuteExactScanAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, string activityName, string sql,
        IReadOnlyList<KeyValuePair<string, object?>> parameters, int keyCount, bool readCount, CancellationToken ct,
        int statementTimeoutMs)
        where TKey : notnull
    {
        try
        {
            var (ids, total) = await ExecuteIdsAndCountNamedCoreAsync<TKey>(
                connection, transaction, activityName, sql, parameters, keyCount, readCount, ct,
                efSearch: null, vectorSettings: new VectorSessionSettings(DisableIndexScan: true, HnswIterativeScan.Off, 0),
                statementTimeoutMs);
            return (ids, total, TimedOut: false);
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            return ([], 0, TimedOut: true);
        }
    }

    private async Task<(List<TKey> Ids, int? TotalCount)> ExecuteIdsAndCountNamedCoreAsync<TKey>(
        DbConnection connection, DbTransaction? transaction, string activityName, string sql,
        IReadOnlyList<KeyValuePair<string, object?>> parameters, int keyCount, bool readCount, CancellationToken ct,
        int? efSearch, VectorSessionSettings? vectorSettings, int? statementTimeoutMs)
        where TKey : notnull
    {
        using var activity = FerretDiagnostics.ActivitySource.StartActivity(activityName, ActivityKind.Client);
        activity?.SetTag(Tags.DbSystem, "postgresql");
        if (_options.LogStatements) activity?.SetTag(Tags.DbStatement, sql);
        LogStatementDebug(sql);

        // Vector queries must run inside an explicit transaction so that the SET LOCAL
        // settings (hnsw.ef_search, iterative_scan, disabling index scans for the exact-scan
        // filter path, or a statement timeout guarding it) apply to the ranking SELECT on the
        // same connection/transaction (otherwise Npgsql may split the batch and the
        // session-local setting is lost).
        // Inside a caller's transaction Ferret opens no transaction of its own: the settings run
        // under a savepoint that is rolled back after the query, so they cannot leak into the
        // caller's later statements and the caller's own SET LOCALs (e.g. an RLS tenant) stay visible.
        DbTransaction? tx = null;
        var hasSettings = efSearch is not null || vectorSettings is not null;
        var savepoint = hasSettings && await HasTransactionBlockAsync(connection, transaction, ct);
        var failed = true;
        try
        {
            // Inside the try so a failing SET rolls back the savepoint / own transaction.
            if (hasSettings)
            {
                if (!savepoint) tx = await connection.BeginTransactionAsync(ct);
                await using var setCmd = connection.CreateCommand();
                setCmd.Transaction = tx ?? transaction;
                var setSql = new StringBuilder();
                if (savepoint) setSql.Append("SAVEPOINT ferret_vector; ");
                if (efSearch is { } ef)
                    setSql.Append($" SET LOCAL hnsw.ef_search = {ef};");
                if (vectorSettings is { } vs)
                {
                    if (vs.DisableIndexScan)
                    {
                        // Forces the exact-scan path: with index scans off, Postgres has no
                        // way to use the HNSW index and falls back to a sequential scan over
                        // the (already filtered, small) candidate set, ordered exactly.
                        setSql.Append(" SET LOCAL enable_indexscan = off;");
                        setSql.Append(" SET LOCAL enable_indexonlyscan = off;");
                    }
                    else if (vs.IterativeScan != HnswIterativeScan.Off)
                    {
                        var mode = vs.IterativeScan == HnswIterativeScan.StrictOrder ? "strict_order" : "relaxed_order";
                        setSql.Append($" SET LOCAL hnsw.iterative_scan = {mode};");
                        setSql.Append($" SET LOCAL hnsw.max_scan_tuples = {vs.MaxScanTuples};");
                    }
                }
                // Last, so the other SETs never run under the (possibly 1 ms) timeout.
                if (statementTimeoutMs is { } timeout)
                    setSql.Append($" SET LOCAL statement_timeout = {timeout};");
                setCmd.CommandText = setSql.ToString();
                await setCmd.ExecuteNonQueryAsync(ct);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = tx ?? transaction;
            command.CommandText = sql;
            foreach (var kvp in parameters)
                command.AddParameter(kvp.Key, kvp.Value);

            var ids = new List<TKey>();
            int? total = readCount ? 0 : null;
            var countColumn = keyCount;
            // Read and fully drain the reader inside its own scope so it is disposed
            // before the transaction is committed — committing while a reader is still
            // open on the same connection throws "a command is already in progress".
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(ReadKey<TKey>(reader, keyCount));
                    if (readCount && total == 0) total = reader.GetInt32(countColumn);
                }
            }
            activity?.SetTag(Tags.RowCount, ids.Count);
            if (total is { } t) activity?.SetTag(Tags.TotalCount, t);

            if (tx is not null) await tx.CommitAsync(ct);
            failed = false;
            return (ids, total);
        }
        catch (PostgresException pgEx) when (IsMissingExtensionError(pgEx))
        {
            if (tx is not null) await tx.RollbackAsync(CancellationToken.None);
            throw MissingExtensionException(pgEx);
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync();
            if (savepoint) await RollbackVectorSavepointAsync(connection, transaction, failed, ct);
        }
    }

    // The ranking query is read-only, so rolling back only reverts the SET LOCALs and clears a
    // failed statement (e.g. QueryCanceled), leaving the caller's transaction healthy for the
    // exact-scan fallback and for the caller's own later statements.
    private static async Task RollbackVectorSavepointAsync(
        DbConnection connection, DbTransaction? transaction, bool failed, CancellationToken ct)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "ROLLBACK TO SAVEPOINT ferret_vector; RELEASE SAVEPOINT ferret_vector";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch when (failed)
        {
            // Keep the original failure; a broken connection will surface it anyway.
        }
    }

    /// <summary>
    /// True when the connection really is inside a transaction block: the session has an open
    /// DbTransaction, or an ambient <c>TransactionScope</c> the connection is enlisted in. A scope
    /// the connection did not join (opened before it, or Enlist=false) has no block, and SAVEPOINT
    /// would fail there, so that case reports false and the caller uses its own transaction.
    /// </summary>
    internal static async Task<bool> HasTransactionBlockAsync(
        DbConnection connection, DbTransaction? transaction, CancellationToken ct)
    {
        if (transaction is not null) return true;
        if (System.Transactions.Transaction.Current is null) return false;
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SAVEPOINT ferret_probe";
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.CommandText = "RELEASE SAVEPOINT ferret_probe";
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == PostgresErrorCodes.NoActiveSqlTransaction)
        {
            return false;
        }
    }

    private static string FormatVector(float[] vector) =>
        "[" + string.Join(",", vector.Select(f => f.ToString(CultureInfo.InvariantCulture))) + "]";

    /// <summary>
    /// Turns a missing-extension <see cref="PostgresException"/> (undefined_function
    /// 42883 for <c>similarity()</c>/<c>&lt;=&gt;</c>/<c>%</c>, or undefined_object 42704)
    /// into an actionable <see cref="InvalidOperationException"/>. The common retrofit
    /// failure is querying before pg_trgm/vector is installed; the raw Postgres error
    /// doesn't say that. Does not attempt to identify which extension — the same SQL
    /// state covers both, and naming both is cheap and correct either way.
    /// The SQL state alone is not enough (an operator type mismatch such as
    /// <c>enum = integer</c> is also 42883), so the message must name a trigram or vector object.
    /// </summary>
    internal static bool IsMissingExtensionError(PostgresException pgEx) =>
        pgEx.SqlState is PostgresErrorCodes.UndefinedFunction or PostgresErrorCodes.UndefinedObject
        && ExtensionMarkers.Any(m => pgEx.MessageText.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] ExtensionMarkers =
        ["similarity", "trgm", "vector", " % ", "<=>", "<->", "<#>"];

    private static InvalidOperationException MissingExtensionException(PostgresException pgEx) =>
        new(
            "Ferret: the query failed because a required PostgreSQL extension is missing " +
            "(pg_trgm for trigram search, vector for vector search). Apply the Ferret " +
            "migration for this entity, or run CREATE EXTENSION manually. See " +
            $"docs/migrations.md. Original error: {pgEx.MessageText}",
            pgEx);

    private static TKey ReadKey<TKey>(DbDataReader reader, int keyCount)
        where TKey : notnull
    {
        if (keyCount == 1)
            return (TKey)reader.GetValue(0);

        var parts = new object[keyCount];
        for (var i = 0; i < keyCount; i++)
            parts[i] = reader.GetValue(i);
        return (TKey)(object)parts;
    }

    private async Task<List<T>> HydrateOrderedAsync<T, TKey>(
        IFerretSession session, DbConnection connection, EntityMetadata meta, EntityModel model,
        List<TKey> rankedIds, IReadOnlyCollection<string> ignoredFilters, CancellationToken ct)
        where T : class where TKey : notnull
    {
        using var activity = FerretDiagnostics.ActivitySource.StartActivity("ferret.hydrate", ActivityKind.Client);
        activity?.SetTag(Tags.Entity, meta.TableName);
        activity?.SetTag(Tags.RowCount, rankedIds.Count);

        var hydrationSql = BuildHydrationSql(meta);
        if (_options.LogStatements) activity?.SetTag(Tags.DbStatement, hydrationSql);
        LogStatementDebug(hydrationSql);

        var hydrationParams = BuildHydrationParameters(meta, rankedIds);
        var hydrated = await session.Hydrator.HydrateAsync<T>(connection,
            new HydrationRequest(hydrationSql, hydrationParams) { IgnoredQueryFilters = ignoredFilters }, ct);

        if (!meta.IsComposite)
        {
            var keyProp = typeof(T).GetProperty(model.KeyPropertyName)!;
            var lookup = hydrated.ToDictionary(e => (TKey)keyProp.GetValue(e)!);
            return rankedIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
        }

        var keyProps = model.Key.Select(k => typeof(T).GetProperty(k.PropertyName)!).ToArray();
        var compositeLookup = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var e in hydrated)
            compositeLookup[CompositeKeyString(keyProps.Select(p => p.GetValue(e)))] = e;
        return rankedIds
            .Select(id => CompositeKeyString((object[])(object)id!))
            .Where(compositeLookup.ContainsKey)
            .Select(k => compositeLookup[k])
            .ToList();
    }

    private static string CompositeKeyString(IEnumerable<object?> parts) =>
        string.Join('\u001f', parts.Select(p => p switch
        {
            Guid g => g.ToString("N"),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            null => "\0",
            _ => p.ToString() ?? "",
        }));

    internal static string BuildHydrationSql(EntityMetadata meta)
    {
        if (!meta.IsComposite)
            return $"SELECT * FROM {meta.QuotedTable} WHERE {meta.Dialect.QuoteIdentifier(meta.IdColumnName)} = ANY({{0}})";

        var columns = string.Join(", ", meta.Key.Select(k => meta.Dialect.QuoteIdentifier(k.ColumnName)));
        var unnestArgs = string.Join(", ", Enumerable.Range(0, meta.Key.Count).Select(i => $"{{{i}}}"));
        return $"SELECT * FROM {meta.QuotedTable} WHERE ({columns}) IN (SELECT * FROM unnest({unnestArgs}))";
    }

    private static IReadOnlyList<object?> BuildHydrationParameters<TKey>(
        EntityMetadata meta, List<TKey> rankedIds)
        where TKey : notnull
    {
        if (!meta.IsComposite)
            return [rankedIds.ToArray()];

        var arrays = new object?[meta.Key.Count];
        for (var col = 0; col < meta.Key.Count; col++)
        {
            var typed = Array.CreateInstance(meta.Key[col].ClrType, rankedIds.Count);
            for (var row = 0; row < rankedIds.Count; row++)
            {
                var parts = (object[])(object)rankedIds[row]!;
                typed.SetValue(parts[col], row);
            }
            arrays[col] = typed;
        }
        return arrays;
    }

    private void LogStatementDebug(string sql)
    {
        if (_options.LogStatements && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Ferret SQL: {Sql}", sql);
    }

    private void ObserveSlowQuery(Activity? activity, Stopwatch sw, string table, string mode)
    {
        sw.Stop();
        var ms = sw.Elapsed.TotalMilliseconds;
        activity?.SetTag("ferret.duration_ms", ms);
        if (_options.SlowQueryThresholdMs > 0 && ms >= _options.SlowQueryThresholdMs)
        {
            _logger.LogWarning(
                "Ferret slow query: table={Table} mode={Mode} duration_ms={Duration} threshold_ms={Threshold}",
                table, mode, ms, _options.SlowQueryThresholdMs);
        }
    }

    private void RecordFailure(Activity? activity, Exception ex, string table, string mode)
    {
        if (ex is FerretQueryException)
        {
            // A request fault, not a service failure: no Error status, no error log.
            activity?.AddTag("exception.type", ex.GetType().FullName);
            return;
        }
        activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
        activity?.AddTag("exception.type", ex.GetType().FullName);
        _logger.LogError(ex, "Ferret query failed: table={Table} mode={Mode}", table, mode);
    }
}

/// <summary>
/// Session-local pgvector knobs applied alongside <c>SET LOCAL hnsw.ef_search</c> in
/// <see cref="FerretEngine.ExecuteIdsAndCountNamedAsync{TKey}"/>. <see cref="DisableIndexScan"/>
/// forces the exact-scan filter path; otherwise <see cref="IterativeScan"/> and
/// <see cref="MaxScanTuples"/> apply pgvector's iterative-scan knobs to the (still
/// index-backed) ranking query.
/// </summary>
internal readonly record struct VectorSessionSettings(
    bool DisableIndexScan,
    HnswIterativeScan IterativeScan,
    int MaxScanTuples);
