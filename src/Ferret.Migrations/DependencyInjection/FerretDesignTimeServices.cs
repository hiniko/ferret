using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.DependencyInjection;

/// <summary>
/// EF Core design-time entry point for Ferret. The Ferret.Migrations package registers it on the
/// consuming project via <c>[assembly: DesignTimeServicesReference]</c>; it can also be invoked from
/// your own <see cref="IDesignTimeServices"/> (applying Ferret twice is a no-op).
/// </summary>
public sealed class FerretDesignTimeServices : IDesignTimeServices
{
    /// <inheritdoc />
    public void ConfigureDesignTimeServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // EF runs referenced design-time services before the provider's. On the provider-only path
        // (dotnet ef dbcontext scaffold) no differ is registered yet and nothing is diffed: skip, don't throw.
        if (services.Any(d => d.ServiceType == typeof(IMigrationsModelDiffer) && !d.IsKeyedService))
            services.AddFerretMigrations();
    }
}
