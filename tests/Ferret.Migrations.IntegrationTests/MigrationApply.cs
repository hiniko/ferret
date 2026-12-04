using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.IntegrationTests;

internal static class MigrationApply
{
    /// <summary>The Ferret-wrapped differ, wired as `dotnet ef` would via FerretDesignTimeServices.</summary>
    public static IMigrationsModelDiffer Differ(DbContext ctx)
    {
        var services = new ServiceCollection()
            .AddEntityFrameworkDesignTimeServices()
            .AddDbContextDesignTimeServices(ctx);
        new FerretDesignTimeServices().ConfigureDesignTimeServices(services);
        return services.BuildServiceProvider().GetRequiredService<IMigrationsModelDiffer>();
    }

    /// <summary>Runs ops through EF's runtime migration path (honours SuppressTransaction).</summary>
    public static async Task ApplyAsync(DbContext ctx, IReadOnlyList<MigrationOperation> ops, IModel? model)
    {
        var commands = ctx.GetService<IMigrationsSqlGenerator>().Generate(ops, model);
        await ctx.GetService<IMigrationCommandExecutor>()
            .ExecuteNonQueryAsync(commands, ctx.GetService<IRelationalConnection>());
    }
}
