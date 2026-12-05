using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.EntityFrameworkCore.DependencyInjection;

internal static class IsolatedContext
{
    // Same options minus the application service provider, so OnModelCreating cannot re-enter DI;
    // ActivatorUtilities still resolves any extra constructor dependencies from services.
    public static TContext Build<TContext>(IServiceProvider services, DbContextOptions<TContext> options)
        where TContext : DbContext
    {
        var coreExtension = ((DbContextOptions)options).FindExtension<CoreOptionsExtension>()
            ?? new CoreOptionsExtension();
        var strippedOptions = ((DbContextOptions)options).WithExtension(coreExtension.WithApplicationServiceProvider(null));
        return ActivatorUtilities.CreateInstance<TContext>(services, strippedOptions);
    }
}
