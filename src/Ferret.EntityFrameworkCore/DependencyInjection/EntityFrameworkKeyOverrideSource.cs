using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.EntityFrameworkCore.DependencyInjection;

/// <summary>
/// Resolves composite (and single) key overrides from a <typeparamref name="TContext"/>
/// EF model so the runtime <see cref="EntityRegistry"/> auto-fills keys for scanned
/// entities that do not name them via <c>[SearchableEntity(KeyProperties = ...)]</c>.
/// </summary>
// OnModelCreating's UseFerretSearchableAnnotations(this, ...) resolves EntityRegistry; an isolated context cannot re-enter DI.
internal sealed class EntityFrameworkKeyOverrideSource<TContext> : IEntityKeyOverrideSource
    where TContext : DbContext
{
    private readonly IServiceProvider _services;

    public EntityFrameworkKeyOverrideSource(IServiceProvider services) => _services = services;

    public IReadOnlyDictionary<Type, IReadOnlyList<string>> GetKeyOverrides(IEnumerable<Type> entityTypes)
    {
        using var scope = _services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<TContext>>();
        using var isolated = BuildIsolatedContext(scope.ServiceProvider, options);
        var model = isolated.Model;

        var result = new Dictionary<Type, IReadOnlyList<string>>();
        foreach (var clrType in entityTypes)
        {
            var efType = model.FindEntityType(clrType);
            if (efType is null)
                continue;

            // Honour an explicit attribute key; only auto-fill from the EF primary key
            // when the attribute leaves the key unset. ResolveKeyProperties enforces that
            // a keyed EF entity exists, failing loudly rather than falling back silently.
            var attribute = clrType.GetCustomAttribute<SearchableEntityAttribute>();
            result[clrType] = FerretEntityFrameworkExtensions.ResolveKeyProperties(efType, attribute);
        }

        return result;
    }

    // Same options minus the application service provider, so OnModelCreating cannot re-enter DI;
    // ActivatorUtilities still resolves any extra constructor dependencies from services.
    private static TContext BuildIsolatedContext(IServiceProvider services, DbContextOptions<TContext> options)
    {
        var coreExtension = ((DbContextOptions)options).FindExtension<CoreOptionsExtension>()
            ?? new CoreOptionsExtension();
        var strippedOptions = ((DbContextOptions)options).WithExtension(coreExtension.WithApplicationServiceProvider(null));
        return ActivatorUtilities.CreateInstance<TContext>(services, strippedOptions);
    }
}
