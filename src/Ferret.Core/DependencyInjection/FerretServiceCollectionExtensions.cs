using System;
using System.Reflection;
using Ferret.Abstractions.Embeddings;
using Ferret.Abstractions.Querying;
using Ferret.Core.Backends.FullText;
using Ferret.Core.Backends.Hybrid;
using Ferret.Core.Backends.Vector;
using Ferret.Core.Engine.Reindex;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ferret.Core.DependencyInjection;

public static class FerretServiceCollectionExtensions
{
    public static IServiceCollection AddFerret(this IServiceCollection services, Action<FerretOptions> configure)
    {
        var builder = new FerretBuilder(services);
        configure(builder.Options);

        services.AddSingleton<INamingStrategy>(_ =>
            (INamingStrategy)Activator.CreateInstance(builder.Options.NamingStrategyType)!);
        services.AddSingleton<ISqlDialect, PostgresDialect>();

        EntityRegistry BuildRegistry(IServiceProvider sp)
        {
            var naming = sp.GetRequiredService<INamingStrategy>();
            var entityTypes = builder.Options.ScannedAssemblies
                .SelectMany(a => a.GetTypes())
                .Where(t => (t.IsPublic || t.IsNestedPublic) && t.GetCustomAttribute<SearchableEntityAttribute>() is not null)
                .ToList();
            var ftDefaults = new FullTextResolverDefaults(
                builder.Options.FullText.DefaultConfig,
                builder.Options.FullText.DefaultReindex,
                builder.Options.FullText.WeightBuckets.A,
                builder.Options.FullText.WeightBuckets.B,
                builder.Options.FullText.WeightBuckets.C);

            // Adapters (e.g. EF Core) may auto-fill composite keys the attribute does
            // not name. Merge every registered source; declaration order is preserved.
            var overrides = new Dictionary<Type, IReadOnlyList<string>>();
            foreach (var source in sp.GetServices<IEntityKeyOverrideSource>())
            {
                foreach (var (type, keys) in source.GetKeyOverrides(entityTypes))
                    overrides[type] = keys;
            }

            var efNaming = new Dictionary<Type, EntityNaming>();
            foreach (var source in sp.GetServices<IEntityNamingSource>())
            {
                foreach (var (type, names) in source.GetNaming(entityTypes))
                    efNaming[type] = names;
            }

            var efNullability = new Dictionary<Type, IReadOnlyDictionary<string, bool>>();
            foreach (var source in sp.GetServices<IEntityNullabilitySource>())
            {
                foreach (var (type, nullable) in source.GetNullability(entityTypes))
                    efNullability[type] = nullable;
            }

            return EntityRegistry.Build(entityTypes, naming, ftDefaults,
                overrides.Count > 0 ? overrides : null,
                efNaming.Count > 0 ? efNaming : null,
                efNullability.Count > 0 ? efNullability : null);
        }

        services.AddSingleton(BuildRegistry);

        if (builder.Options.TrigramEnabled)
        {
            services.AddSingleton(builder.Options.Trigram);
            services.AddSingleton<ISearchBackend>(sp =>
                new TrigramSearchBackend(sp.GetRequiredService<ISqlDialect>(), sp.GetRequiredService<TrigramOptions>()));
        }

        if (builder.Options.FullTextEnabled)
        {
            services.AddSingleton(builder.Options.FullText);
            services.AddSingleton<ISearchBackend>(sp =>
                new FullTextSearchBackend(
                    sp.GetRequiredService<ISqlDialect>(),
                    sp.GetRequiredService<FullTextOptions>()));
            services.AddSingleton<IReindexRunner>(sp =>
                new ReindexRunner(
                    sp.GetRequiredService<EntityRegistry>(),
                    sp.GetRequiredService<FullTextOptions>(),
                    sp.GetRequiredService<FerretRuntimeOptions>(),
                    sp.GetService<ILogger<ReindexRunner>>()));
        }

        if (builder.Options.VectorEnabled)
        {
            services.AddSingleton(builder.Options.Vector);
            builder.Options.Vector.ApplyHttpClientRegistration(services);

            var factory = builder.Options.Vector.EmbeddingProviderFactory
                ?? throw new InvalidOperationException(
                    "UseVectorSearch requires an embedding provider. Call UseVectorSearch(v => v.UseEmbeddingProvider(...)).");
            services.AddSingleton<IEmbeddingProvider>(sp => factory(sp));

            services.AddSingleton<ISearchBackend>(sp =>
                new VectorSearchBackend(
                    sp.GetRequiredService<ISqlDialect>(),
                    sp.GetRequiredService<VectorOptions>(),
                    sp.GetRequiredService<IEmbeddingProvider>()));
        }

        if (builder.Options.HybridEnabled)
        {
            services.AddSingleton(builder.Options.Hybrid);
        }

        if (builder.Options.Faults.HandlerType is { } faultHandler)
            services.AddSingleton(typeof(IFerretFaultHandler), faultHandler);

        services.AddSingleton(builder.Options.BaseFilters);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFerretBaseFilterProvider, AttributeBaseFilterProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFerretBaseFilterProvider, SoftDeleteConventionProvider>());
        services.AddSingleton<BaseFilterResolver>();

        services.AddSingleton(new FerretRuntimeOptions
        {
            SlowQueryThresholdMs = builder.Options.SlowQueryThresholdMs,
            LogStatements = builder.Options.LogStatements,
            FerretSchema = builder.Options.FerretSchema,
            SourceScoping = builder.Options.SourceScoping,
            PageNumbering = builder.Options.PageNumbering,
            SortedSearchCandidateLimit = builder.Options.SortedSearchCandidateLimit,
        });

        // No IFerretQueryService here: an IFerretSession owns a connection and is built
        // per call, so only an adapter that knows where connections come from can supply
        // one — e.g. AddFerretEntityFrameworkCore<TContext>(). Consumers driving
        // IFerretEngine directly with their own session need no query service at all.
        // FerretEngine's logger parameter is optional, so this resolves even in a container
        // that never called AddLogging().
        services.AddSingleton<IFerretEngine, FerretEngine>();

        services.Configure<PaginationOptions>(o =>
        {
            o.DefaultLimit = builder.Options.DefaultLimit;
            o.MaxLimit = builder.Options.MaxLimit;
            o.PageNumbering = builder.Options.PageNumbering;
        });

        return services;
    }
}
