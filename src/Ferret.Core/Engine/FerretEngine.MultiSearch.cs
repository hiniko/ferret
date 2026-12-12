using System.Diagnostics;
using System.Globalization;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Diagnostics;
using Ferret.Core.Engine.MultiSearch;
using Npgsql;
using Tags = Ferret.Core.Diagnostics.FerretDiagnostics.Tags;

namespace Ferret.Core.Engine;

internal sealed partial class FerretEngine
{
    public async Task<MultiSearchResult> MultiSearchAsync(
        IFerretSession session,
        MultiSearchQuery query,
        CancellationToken ct = default)
    {
        try
        {
            return await MultiSearchCoreAsync(session, query, ct);
        }
        catch (FerretQueryException ex)
        {
            var surfaced = Surface(ex, null);
            if (surfaced == ex) throw;
            throw surfaced;
        }
    }

    private async Task<MultiSearchResult> MultiSearchCoreAsync(
        IFerretSession session,
        MultiSearchQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Search))
        {
            throw new FerretQueryException(new FerretFault("q", null, FerretFaultKind.Required, query.Search,
                "a non-blank search term is required; there is no browse mode"));
        }
        if (query.Entities.Count == 0)
        {
            throw new InvalidOperationException("Multisearch requires at least one entity registration.");
        }
        if (query.PerEntityLimit < 1)
        {
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                query.PerEntityLimit.ToString(CultureInfo.InvariantCulture), $"must be at least 1; got {query.PerEntityLimit}"));
        }

        using var activity = FerretDiagnostics.ActivitySource.StartActivity("ferret.search.multi", ActivityKind.Client);
        activity?.SetTag(Tags.Mode, "multi");
        activity?.SetTag(Tags.Limit, query.PerEntityLimit);

        var sw = Stopwatch.StartNew();
        try
        {
            var arms = BuildArms(session, query);
            activity?.SetTag(Tags.Entity, string.Join(",", arms.Select(a => a.Model.TableName)));
            var result = await ExecuteMultiSearchAsync(session, arms, ct);
            activity?.SetTag(Tags.RowCount, result.Groups.Sum(g => g.Hits.Count));
            ObserveSlowQuery(activity, sw, "(multi)", "multi");
            return result;
        }
        catch (Exception ex)
        {
            RecordFailure(activity, ex, "(multi)", "multi");
            throw;
        }
    }

    private sealed record MultiSearchArm(
        EntityModel Model,
        CompiledProjection Projection,
        string Sql,
        IReadOnlyList<KeyValuePair<string, object?>> Parameters);

    private List<MultiSearchArm> BuildArms(IFerretSession session, MultiSearchQuery query)
    {
        var definitions = query.Entities;
        var models = definitions.Select(d => _registry.Get(d.EntityType)).ToList();

        if (query.Types is { Count: > 0 })
        {
            var known = models.Select(m => m.TableName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = query.Types.Where(t => !known.Contains(t)).ToList();
            if (unknown.Count > 0)
            {
                // Type names are the wire vocabulary here (each group's EntityType), not hidden schema.
                throw new FerretQueryException(new FerretFault("types", null, FerretFaultKind.InvalidValue,
                    string.Join(",", unknown),
                    $"unknown type(s): {string.Join(", ", unknown)}. Valid types: {string.Join(", ", known)}"));
            }
        }

        var term = query.Search.Trim();
        var arms = new List<MultiSearchArm>();
        for (var i = 0; i < definitions.Count; i++)
        {
            var model = models[i];
            if (query.Types is { Count: > 0 }
                && !query.Types.Contains(model.TableName, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (model.VectorGroups.Count > 0
                || model.SearchableProperties.Any(p => p.Backend == SearchBackend.Vector)
                || model.HybridConfig is { } hc && hc.Backends.Any(b => b.Backend == SearchBackend.Vector))
            {
                throw new NotSupportedException(
                    $"Entity '{model.TableName}': vector backends (alone or in a hybrid) are not supported in multisearch v1; trigram, fulltext and trigram+fulltext hybrid only.");
            }

            // Per-entity filters are server-only (set in code, never bound from the query string),
            // so they are trusted like base filters: any mapped property, any operator.
            foreach (var clause in definitions[i].Filters)
            {
                if (!model.ColumnByPropertyName.ContainsKey(clause.Field))
                    throw new InvalidOperationException(
                        $"Multi-search filter on '{model.TableName}' names unknown property '{clause.Field}'.");
            }
            arms.Add(BuildArm(session, model, definitions[i], term, query.PerEntityLimit,
                [.. ResolveBaseClauses(model, query.DisabledBaseFilters), .. definitions[i].Filters]));
        }
        return arms;
    }

    private MultiSearchArm BuildArm(
        IFerretSession session, EntityModel model, MultiSearchEntityDefinition definition,
        string term, int perEntityLimit, IReadOnlyList<FilterClause> serverClauses)
    {
        var dialect = session.Dialect;
        var meta = EntityMetadata.From(model, dialect);
        var projection = ProjectionTranslator.Translate(definition.Projection, model);
        var keyColumns = model.Key.Select(k => k.ColumnName).ToList();

        // Scope rule as in single-entity search: the full-text arm takes the scope, trigram
        // (already reading the source table) the bare predicate. Both restrict before top-k.
        var (predicate, scope) = BuildScope([], serverClauses, meta, "e", "f", 0);

        if (model.HybridConfig is { } hybrid)
        {
            // Same fusion as a single-entity hybrid search; the arm keeps only the fused order.
            var opts = _hybridOptions
                ?? throw new InvalidOperationException("Hybrid entity searched but UseHybridSearch() was not called.");
            var (hybridFragment, _) = BuildHybridFragment(
                model, hybrid, opts, dialect, term, perEntityLimit, 0, meta, null, predicate, scope, emitRank: true);
            return ComposeArm(model, projection, dialect, meta, hybridFragment, scope, idAliasedAsId: false);
        }

        var backend = ResolveBackend(model);
        var request = new RankedCandidateRequest
        {
            SourceTable = model.TableName,
            KeyColumns = keyColumns,
            SearchTerm = term,
            Depth = perEntityLimit,
            CteName = "msq",
        };

        SearchSqlFragment fragment;
        switch (backend)
        {
            case FullTextSearchBackend ft:
            {
                var ftSchema = SidecarSchemaOf(ft.SidecarSchema, model);
                fragment = ft.BuildRankedCandidate(request with { SidecarSchema = ftSchema }, new FullTextSqlContext
                {
                    SourceTable = model.TableName,
                    QuotedSourceTable = model.QuotedTable(dialect),
                    IdColumn = model.KeyColumnName,
                    SearchTerm = term,
                    Groups = model.FullTextGroups,
                    Limit = perEntityLimit,
                    Offset = 0,
                    SidecarSchema = ftSchema,
                    KeyColumns = meta.IsComposite ? keyColumns : null,
                    CandidatePredicateSql = scope?.Sql,
                });
                break;
            }
            case TrigramSearchBackend tg:
            {
                fragment = tg.BuildRankedCandidate(request, new SearchContext
                {
                    Properties = model.SearchableProperties,
                    SearchTerm = term,
                    IdColumn = model.KeyColumnName,
                    QuotedTable = model.QuotedTable(dialect),
                    HasCandidateIds = false,
                    KeyColumns = meta.IsComposite ? keyColumns : null,
                    CandidatePredicateSql = predicate?.Sql,
                });
                break;
            }
            default:
                throw new NotSupportedException(
                    $"Entity '{model.TableName}': backend '{backend.Name}' is not supported in multisearch v1.");
        }

        return ComposeArm(model, projection, dialect, meta, fragment, scope, backend is FullTextSearchBackend);
    }

    private static MultiSearchArm ComposeArm(
        EntityModel model, CompiledProjection projection, ISqlDialect dialect, EntityMetadata meta,
        SearchSqlFragment fragment, SqlFragment? scope, bool idAliasedAsId)
    {
        var parameters = new List<KeyValuePair<string, object?>>(fragment.Parameters);
        if (scope is { } sc)
        {
            for (var j = 0; j < sc.Parameters.Count; j++)
                parameters.Add(new KeyValuePair<string, object?>($"@f{j}", sc.Parameters[j]));
        }

        var quotedKeyCols = model.Key.Select(k => dialect.QuoteIdentifier(k.ColumnName)).ToList();
        // Single-key fulltext fragments alias their key output as "id"; every other shape keeps real column names.
        IReadOnlyList<string> rankedKeyCols = meta.IsComposite
            ? quotedKeyCols
            : [idAliasedAsId ? "id" : quotedKeyCols[0]];

        var joinConditions = string.Join(" AND ",
            quotedKeyCols.Select((col, idx) => $"e.{col} = r.{rankedKeyCols[idx]}"));
        var slotSelects = projection.ColumnNames.Count > 0
            ? string.Join(", ", projection.ColumnNames.Select(col => $"e.{dialect.QuoteIdentifier(col)}"))
            : "1";
        var sql =
            $"SELECT {slotSelects}\n" +
            $"FROM (\n{fragment.Sql}\n) r\n" +
            $"JOIN {model.QuotedTable(dialect)} e ON {joinConditions}\n" +
            "ORDER BY r.rnk";

        return new MultiSearchArm(model, projection, sql, parameters);
    }

    private async Task<MultiSearchResult> ExecuteMultiSearchAsync(
        IFerretSession session, List<MultiSearchArm> arms, CancellationToken ct)
    {
        var connection = await session.OpenConnectionAsync(ct);

        await using var batch = connection.CreateBatch();
        batch.Transaction = session.CurrentTransaction;
        foreach (var arm in arms)
        {
            var command = batch.CreateBatchCommand();
            command.CommandText = arm.Sql;
            foreach (var (name, value) in arm.Parameters)
            {
                command.AddParameter(name, value);
            }
            batch.BatchCommands.Add(command);
            LogStatementDebug(arm.Sql);
        }

        var groups = new List<MultiSearchGroup>(arms.Count);
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(ct);
            for (var i = 0; i < arms.Count; i++)
            {
                var arm = arms[i];
                var slotCount = arm.Projection.ColumnNames.Count;
                var hits = new List<object>();

                while (await reader.ReadAsync(ct))
                {
                    var values = new object?[slotCount];
                    for (var s = 0; s < slotCount; s++)
                    {
                        var raw = reader.GetValue(s);
                        values[s] = raw is DBNull ? null : raw;
                    }

                    hits.Add(arm.Projection.Materializer(values));
                }

                groups.Add(new MultiSearchGroup { EntityType = arm.Model.TableName, Hits = hits });
                if (i < arms.Count - 1)
                {
                    await reader.NextResultAsync(ct);
                }
            }
        }
        catch (PostgresException pgEx) when (IsMissingExtensionError(pgEx))
        {
            throw MissingExtensionException(pgEx);
        }

        return new MultiSearchResult { Groups = groups };
    }
}
