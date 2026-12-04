using System.Reflection;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Sql;
using Ferret.Core.Configuration;
using Ferret.Core.DependencyInjection;
using Ferret.Core.Engine;
using Ferret.Core.Engine.Reindex;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Ferret.Tools.Cli;

internal sealed class ReindexCliContext
{
    private readonly IReadOnlyList<Assembly> _entityAssemblies;
    private readonly Lazy<ServiceProvider> _provider;

    public ReindexCliContext(IReadOnlyList<Assembly> entityAssemblies)
    {
        _entityAssemblies = entityAssemblies;
        _provider = new Lazy<ServiceProvider>(BuildProvider);
    }

    /// <summary>Schema of Ferret's own tables. Set before the first <see cref="Provider"/> use.</summary>
    public string FerretSchema { get; set; } = "public";

    private ServiceProvider Provider => _provider.Value;

    public EntityRegistry Registry => Provider.GetRequiredService<EntityRegistry>();
    public IReindexRunner Runner => Provider.GetRequiredService<IReindexRunner>();
    public ISqlDialect Dialect => Provider.GetRequiredService<ISqlDialect>();

    /// <summary>
    /// Job rows belonging to the resolved entity: its <c>schema.table</c> identity, or, when it is the
    /// only registered model with its table, a bare or otherwise-qualified name with that table. This is
    /// how <c>ReindexRunner</c> resolves jobs, so a job enqueued under an EF-only schema still matches.
    /// Bind with <see cref="BindEntity"/>.
    /// </summary>
    public const string EntityMatchSql = """
        ("entity" = @entity OR (@table::text IS NOT NULL AND ("entity" = @table OR right("entity", length(@table) + 1) = '.' || @table)))
        """;

    public static void BindEntity(NpgsqlCommand command, string jobEntity, string? table)
    {
        command.Parameters.AddWithValue("entity", jobEntity);
        command.Parameters.Add(new NpgsqlParameter("table", NpgsqlDbType.Text) { Value = (object?)table ?? DBNull.Value });
    }

    public bool TryResolveEntity(string entity, out string jobEntity, out string? table)
    {
        var type = _entityAssemblies
            .SelectMany(SafeGetTypes)
            .FirstOrDefault(t =>
                (t.IsPublic || t.IsNestedPublic)
                && t.GetCustomAttribute<SearchableEntityAttribute>() is not null
                && (string.Equals(t.Name, entity, StringComparison.Ordinal)
                    || string.Equals(t.FullName, entity, StringComparison.Ordinal)));

        if (type is null)
        {
            jobEntity = "";
            table = null;
            return false;
        }

        var model = Registry.Get(type);
        jobEntity = ReindexJobIdentity.For(model.Schema, model.TableName);
        table = Registry.All.Count(m => m.TableName == model.TableName) == 1 ? model.TableName : null;
        return true;
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFerret(opts =>
        {
            foreach (var asm in _entityAssemblies)
                opts.ScanAssembly(asm);
            opts.UseFerretSchema(FerretSchema);
            opts.UseFullTextSearch();
        });
        return services.BuildServiceProvider();
    }

    private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }
}
