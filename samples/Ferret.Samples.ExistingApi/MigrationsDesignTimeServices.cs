using Ferret.Migrations.DependencyInjection;
using Microsoft.EntityFrameworkCore.Design;

namespace Ferret.Example.ExistingApi;

public sealed class MigrationsDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection services)
    {
        new FerretDesignTimeServices().ConfigureDesignTimeServices(services);
    }
}
