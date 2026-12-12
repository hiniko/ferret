using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.EntityFrameworkCore.DependencyInjection;

/// <summary>Reports <c>IProperty.IsNullable</c> from the <typeparamref name="TContext"/> model.</summary>
internal sealed class EntityFrameworkNullabilitySource<TContext> : IEntityNullabilitySource
    where TContext : DbContext
{
    private readonly IServiceProvider _services;

    public EntityFrameworkNullabilitySource(IServiceProvider services) => _services = services;

    public IReadOnlyDictionary<Type, IReadOnlyDictionary<string, bool>> GetNullability(IEnumerable<Type> entityTypes)
    {
        using var scope = _services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<TContext>>();
        using var isolated = IsolatedContext.Build<TContext>(scope.ServiceProvider, options);
        var model = isolated.Model;

        var result = new Dictionary<Type, IReadOnlyDictionary<string, bool>>();
        foreach (var clrType in entityTypes)
        {
            var efType = model.FindEntityType(clrType);
            if (efType is null)
                continue;

            var props = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var p in efType.GetProperties())
                if (p.PropertyInfo is not null)
                    props[p.Name] = p.IsNullable;
            result[clrType] = props;
        }

        return result;
    }
}
