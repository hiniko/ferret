using Ferret.Abstractions.Querying;
using Ferret.EntityFrameworkCore.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ferret.EntityFrameworkCore.DependencyInjection;

public static class FerretEntityFrameworkExtensions
{
    /// <summary>
    /// Resolves the ordered key-property names for an entity. Honours an explicit
    /// <see cref="SearchableEntityAttribute.KeyProperties"/> (or <see cref="SearchableEntityAttribute.KeyProperty"/>);
    /// otherwise auto-fills from the EF primary key (<see cref="IEntityType.FindPrimaryKey"/>).
    /// </summary>
    public static IReadOnlyList<string> ResolveKeyProperties(IEntityType entityType, SearchableEntityAttribute? attribute)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        if (attribute?.KeyProperties is { Length: > 0 } explicitKeys)
        {
            return explicitKeys;
        }

        if (attribute is not null
            && attribute.KeyPropertyExplicitlySet
            && !string.Equals(attribute.KeyProperty, "Id", StringComparison.Ordinal))
        {
            return [attribute.KeyProperty];
        }

        var primaryKey = entityType.FindPrimaryKey()
            ?? throw new InvalidOperationException(
                $"Entity {entityType.ClrType.Name} has no primary key. Configure one via HasKey or set [SearchableEntity(KeyProperties = ...)].");

        return primaryKey.Properties.Select(p => p.Name).ToList();
    }


    public static IServiceCollection AddFerretEntityFrameworkQueryService<TContext>(
        this IServiceCollection services,
        Action<FerretEntityFrameworkOptions>? configure = null)
        where TContext : DbContext
    {
        // Replace (not Add) so calling this twice, or after another adapter, leaves
        // exactly one IFerretQueryService registration rather than stacking them.
        services.Replace(ServiceDescriptor.Scoped<IFerretQueryService, EntityFrameworkQueryService<TContext>>());
        // Register the key-override source here too: this is the documented entry point,
        // so a composite-PK EF entity that does not name its key via [SearchableEntity]
        // must still auto-fill from the TContext model. TryAddEnumerable de-dupes when
        // AddFerretEntityFrameworkCore<TContext> also runs.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IEntityKeyOverrideSource, EntityFrameworkKeyOverrideSource<TContext>>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IEntityNullabilitySource, EntityFrameworkNullabilitySource<TContext>>());
        var options = new FerretEntityFrameworkOptions();
        configure?.Invoke(options);
        if (options.EfModelNamingEnabled)
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IEntityNamingSource, EntityFrameworkNamingSource<TContext>>());
        // The query service requires EfHydrationOptions; last registration wins, like the query service.
        services.Replace(ServiceDescriptor.Singleton(options.Hydration));
        return services;
    }

    /// <summary>
    /// Wires the EF Core query service and registers a key-override source so the
    /// runtime <see cref="EntityRegistry"/> auto-fills composite (and single) keys
    /// from the <typeparamref name="TContext"/> model for scanned entities that do
    /// not name their key via <c>[SearchableEntity(KeyProperties = ...)]</c>.
    /// Call after <c>AddFerret(...)</c> and <c>AddDbContext&lt;TContext&gt;</c>.
    /// </summary>
    public static IServiceCollection AddFerretEntityFrameworkCore<TContext>(
        this IServiceCollection services,
        Action<FerretEntityFrameworkOptions>? configure = null)
        where TContext : DbContext
    {
        services.AddFerretEntityFrameworkQueryService<TContext>(configure);
        return services;
    }
}
