using Ferret.Core.Backends.FullText;
using Ferret.Core.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ferret.Core.Engine.Reindex;

internal sealed class ReindexRunner : IReindexRunner
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private readonly EntityRegistry _registry;
    private readonly FullTextOptions _options;
    private readonly FerretRuntimeOptions _runtime;
    private readonly ILogger<ReindexRunner>? _logger;

    public ReindexRunner(
        EntityRegistry registry,
        FullTextOptions options,
        FerretRuntimeOptions runtime,
        ILogger<ReindexRunner>? logger = null)
    {
        _registry = registry;
        _options = options;
        _runtime = runtime;
        _logger = logger;
    }

    public Task<int> DrainAsync(IFerretSession session, CancellationToken ct)
        => DrainAsync(session, new ReindexDrainOptions(), ct);

    public async Task<int> DrainAsync(IFerretSession session, ReindexDrainOptions options, CancellationToken ct = default)
    {
        var connection = (NpgsqlConnection)await session.OpenConnectionAsync(ct);

        var staleAfter = options.StaleClaimAfter ?? StaleAfter;

        var processor = new ReindexJobProcessor(_runtime.FerretSchema);
        return await processor.DrainAsync(
            connection,
            staleAfter,
            job => Resolve(job, options),
            ct,
            _logger);
    }

    private ReindexRangeRequest Resolve(ReindexJob job, ReindexDrainOptions options)
    {
        var model = _registry.All.FirstOrDefault(m => ReindexJobIdentity.For(m.Schema, m.TableName) == job.Entity);
        if (model is null)
        {
            // Bare names (pre-0.3.0 jobs) and jobs qualified with a schema the registry does not see
            // (EF-only schema without UseEfModelNaming, or the CLI) match on the table part.
            var byTable = _registry.All.Where(m => ReindexJobIdentity.MatchesTable(job.Entity, m.TableName)).ToList();
            if (byTable.Count > 1)
                throw new InvalidOperationException(
                    $"Reindex job entity '{job.Entity}' is ambiguous: it matches " +
                    string.Join(", ", byTable.Select(m => $"'{ReindexJobIdentity.For(m.Schema, m.TableName)}'")) +
                    ". Enqueue the job with the registered schema-qualified name.");
            model = byTable.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"No registered entity maps to reindex job entity '{job.Entity}'.");
        }

        var sidecarTable = FullTextSidecarNaming.TableName(model.TableName, _options);

        return new ReindexRangeRequest
        {
            SidecarTable  = sidecarTable,
            SidecarSchema = _options.SidecarSchema ?? model.Schema,
            SourceTable   = model.TableName,
            SourceSchema  = model.Schema,
            IdColumn      = model.KeyColumnName,
            ColumnSuffix  = _options.ColumnSuffix,
            Groups        = model.FullTextGroups,
            BatchSize     = options.BatchSizeOverride ?? job.BatchSize,
            BatchDelay    = options.BatchDelayOverride ?? _options.ConcurrentBatchDelay,
        };
    }
}
