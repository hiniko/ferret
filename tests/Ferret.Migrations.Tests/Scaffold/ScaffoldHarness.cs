using System.Reflection;
using EntityFrameworkCore.ExtensibleMigrations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
#pragma warning disable EF1001
using Npgsql.EntityFrameworkCore.PostgreSQL.Design.Internal;
#pragma warning restore EF1001

namespace Ferret.Migrations.Tests.Scaffold;

internal static class ScaffoldHarness
{
    public static IServiceProvider DesignServices(DbContext context, Action<IServiceCollection>? configure = null)
    {
        var s = new ServiceCollection()
            .AddEntityFrameworkDesignTimeServices()
            .AddDbContextDesignTimeServices(context);
#pragma warning disable EF1001
        new NpgsqlDesignTimeServices().ConfigureDesignTimeServices(s);
#pragma warning restore EF1001
        (configure ?? WireFerret)(s);
        return s.BuildServiceProvider();
    }

    private static void WireFerret(IServiceCollection s) =>
        new ExtensibleMigrationsDesignTimeServices().ConfigureDesignTimeServices(s);

    public static ScaffoldedMigration Scaffold(IServiceProvider design) =>
        design.GetRequiredService<IMigrationsScaffolder>()
            .ScaffoldMigration("Initial", "Ferret.Migrations.Tests.Scaffolded", null, "C#", dryRun: true);

    public static IModel CompileSnapshot(IServiceProvider design, ScaffoldedMigration m)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(ScaffoldDbContext).Assembly.Location)
            .Distinct()
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(
            "ScaffoldedSnapshot_" + Guid.NewGuid().ToString("N"),
            new[] { m.SnapshotCode, m.MigrationCode, m.MetadataCode }.Select(c => CSharpSyntaxTree.ParseText(c)),
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        if (!emit.Success)
            throw new InvalidOperationException("Snapshot compile failed:\n" + string.Join("\n",
                emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var asm = Assembly.Load(ms.ToArray());
        var type = asm.GetTypes().Single(t => typeof(ModelSnapshot).IsAssignableFrom(t));
        var snapshot = (ModelSnapshot)Activator.CreateInstance(type)!;
        return design.GetRequiredService<ISnapshotModelProcessor>().Process(snapshot.Model)!;
    }
}
