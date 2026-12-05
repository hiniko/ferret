using System.Reflection;
using Ferret.Abstractions.Querying;
using Ferret.Core.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ferret.EntityFrameworkCore.Querying;

public sealed class EntityFrameworkQueryService<TContext> : IFerretQueryService
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly IFerretEngine _engine;
    private readonly ISqlDialect _dialect;
    private readonly EfHydrationOptions _hydration;
    private readonly BaseFilterResolver _baseFilters;
    private readonly ILogger _logger;

    public EntityFrameworkQueryService(
        TContext context, IFerretEngine engine, ISqlDialect dialect,
        EfHydrationOptions hydration, BaseFilterResolver baseFilters,
        ILogger<EntityFrameworkQueryService<TContext>>? logger = null)
    {
        _context = context;
        _engine = engine;
        _dialect = dialect;
        _hydration = hydration;
        _baseFilters = baseFilters;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>
    /// With <see cref="QueryFilterMode.Ignore"/>, warns once per container (first query, not startup) about each
    /// EF query filter on a Ferret entity that no Ferret base filter of the same name replaces.
    /// </summary>
    private EntityFrameworkSession NewSession()
    {
        if (_hydration.QueryFilters == QueryFilterMode.Ignore
            && Interlocked.Exchange(ref _hydration.Warned, 1) == 0)
        {
            try
            {
                foreach (var et in _context.Model.GetEntityTypes())
                {
                    if (et.HasSharedClrType || et.ClrType.GetCustomAttribute<SearchableEntityAttribute>() is null) continue;
                    var names = _baseFilters.Resolve(et.ClrType).Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
                    foreach (var f in et.GetDeclaredQueryFilters().Where(f => f.IsAnonymous || !names.Contains(f.Key!)))
                        _logger.LogWarning(
                            "EF query filter '{Filter}' on {Entity} is ignored during Ferret hydration (QueryFilterMode.Ignore) " +
                            "and no Ferret base filter of that name replaces it, so Ferret's SQL will not apply it.",
                            f.Key ?? "(anonymous)", et.ClrType.Name);
                }
            }
            catch
            {
                Volatile.Write(ref _hydration.Warned, 0); // retry the scan on the next query
                throw;
            }
        }
        return new EntityFrameworkSession(_context, _dialect, _hydration);
    }

    public async Task<OffsetResult<T>> SearchOffsetAsync<T, TKey>(
        PagedQuery<T, TKey> query,
        CancellationToken ct = default)
        where T : class
        where TKey : notnull
    {
        await using var session = NewSession();
        return await _engine.SearchOffsetAsync<T, TKey>(session, query, ct);
    }

    public async Task<CursorResult<T>> SearchCursorAsync<T, TKey>(
        PagedQuery<T, TKey> query,
        CancellationToken ct = default)
        where T : class
        where TKey : notnull
    {
        await using var session = NewSession();
        return await _engine.SearchCursorAsync<T, TKey>(session, query, ct);
    }

    public async Task<MultiSearchResult> MultiSearchAsync(
        MultiSearchQuery query,
        CancellationToken ct = default)
    {
        await using var session = NewSession();
        return await _engine.MultiSearchAsync(session, query, ct);
    }
}
