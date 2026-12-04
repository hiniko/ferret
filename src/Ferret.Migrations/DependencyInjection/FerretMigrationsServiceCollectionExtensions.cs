using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.DependencyInjection;

public static class FerretMigrationsServiceCollectionExtensions
{
    /// <summary>
    /// Wraps the registered <see cref="IMigrationsModelDiffer"/> so migrations carry Ferret's DDL.
    /// Call from your startup project's <c>IDesignTimeServices.ConfigureDesignTimeServices</c>, after
    /// EF Core has registered its services. Calling it more than once is a no-op.
    /// </summary>
    public static IServiceCollection AddFerretMigrations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(FerretMigrationsMarker))) return services;

        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IMigrationsModelDiffer) && !d.IsKeyedService)
            ?? throw new InvalidOperationException(
                "No IMigrationsModelDiffer is registered. Call AddFerretMigrations from your startup project's "
                + "IDesignTimeServices.ConfigureDesignTimeServices, after EF Core has registered its services.");

        services[services.IndexOf(descriptor)] = ServiceDescriptor.Describe(
            typeof(IMigrationsModelDiffer),
            sp => new FerretMigrationsModelDiffer(BuildOriginal(sp, descriptor)),
            descriptor.Lifetime);
        services.AddSingleton<FerretMigrationsMarker>();
        return services;
    }

    private static IMigrationsModelDiffer BuildOriginal(IServiceProvider sp, ServiceDescriptor d) =>
        (IMigrationsModelDiffer)(d.ImplementationFactory?.Invoke(sp)
            ?? d.ImplementationInstance
            ?? ActivatorUtilities.CreateInstance(sp, d.ImplementationType!));

    private sealed class FerretMigrationsMarker;
}
