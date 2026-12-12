using System.Globalization;
using Ferret.Abstractions.Querying;
using Ferret.AspNetCore.FieldNames;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ferret.AspNetCore;

/// <summary>Multi-search as a per-request service: validate, apply per-request filters, search, shape.
/// <c>MapFerretMultiSearch</c> is a thin wrapper; MVC controllers call it directly.</summary>
public sealed class FerretMultiSearch(IFerretQueryService queries, IServiceProvider services)
{
    /// <exception cref="FerretQueryException">A bad <c>q</c>, <c>limit</c> or <c>types</c> (400).</exception>
    /// <exception cref="InvalidOperationException"><paramref name="filters"/> names an entity not in
    /// <paramref name="options"/> (server bug, 500).</exception>
    public async Task<object> SearchAsync(
        MultiSearchApiQuery request,
        MultiSearchEndpointOptions options,
        Action<MultiSearchRequestFilters>? filters = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(request.Q))
        {
            throw new FerretQueryException(new FerretFault("q", null, FerretFaultKind.Required, request.Q, "is required"));
        }

        var limit = request.Limit ?? options.DefaultPerEntityLimit;
        if (limit < 1)
        {
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                limit.ToString(CultureInfo.InvariantCulture), $"must be a positive integer; got '{limit}'"));
        }
        if (limit > options.MaxPerEntityLimit)
        {
            throw new FerretQueryException(new FerretFault("limit", null, FerretFaultKind.OutOfRange,
                limit.ToString(CultureInfo.InvariantCulture), $"exceeds maximum ({options.MaxPerEntityLimit})"));
        }

        var entities = options.Definitions;
        if (filters is not null)
        {
            var extra = new MultiSearchRequestFilters();
            filters(extra);
            foreach (var type in extra.ByType.Keys)
            {
                if (!options.HitShapes.ContainsKey(type))
                {
                    throw new InvalidOperationException(
                        $"Per-request multi-search filter targets {type.Name}, which is not registered in the multi-search options.");
                }
            }
            // ponytail: hand copy of MultiSearchEntityDefinition; a new property would be silently dropped here. Add a copy helper on the definition if it grows.
            entities = options.Definitions.Select(d => extra.ByType.TryGetValue(d.EntityType, out var more)
                ? new MultiSearchEntityDefinition
                {
                    EntityType = d.EntityType,
                    Projection = d.Projection,
                    Filters = d.Filters.Concat(more).ToList(),
                }
                : d).ToList();
        }

        var result = await queries.MultiSearchAsync(new MultiSearchQuery
        {
            Search = request.Q,
            PerEntityLimit = limit,
            Entities = entities,
            Types = request.Types.Count == 0 ? null : request.Types,
        }, ct);

        if (options.Shaper is not null)
        {
            return options.Shaper(result);
        }

        // Hits are partially-populated entities; only projected members go on the wire. Naming: a configured
        // resolver wins, else the app's JSON naming policy, else the member name.
        var resolver = services.GetService<IFerretFieldNameResolver>();
        var policy = services.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
            ?.Value.SerializerOptions.PropertyNamingPolicy;
        return new MultiSearchApiResponse
        {
            Groups = result.Groups.Select(g => new MultiSearchApiGroup
            {
                EntityType = g.EntityType,
                Hits = g.Hits.Select(IReadOnlyDictionary<string, object?> (h) =>
                {
                    var fields = options.HitShapes[h.GetType()];
                    var shaped = new Dictionary<string, object?>(fields.Count);
                    foreach (var field in fields)
                    {
                        shaped[resolver?.ToWire(field.MemberName) ?? policy?.ConvertName(field.MemberName) ?? field.MemberName]
                            = field.Getter(h);
                    }
                    return shaped;
                }).ToList(),
            }).ToList(),
        };
    }
}
