using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.EntityFrameworkCore.DependencyInjection;

/// <summary>Reads table, schema and column names for every mapped entity from the <typeparamref name="TContext"/> EF model.</summary>
internal sealed class EntityFrameworkNamingSource<TContext>(IServiceProvider services) : IEntityNamingSource
    where TContext : DbContext
{
    public IReadOnlyDictionary<Type, EntityNaming> GetNaming(IEnumerable<Type> entityTypes)
    {
        using var scope = services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<TContext>>();
        using var isolated = IsolatedContext.Build(scope.ServiceProvider, options);
        var model = isolated.Model;

        var result = new Dictionary<Type, EntityNaming>();
        foreach (var et in model.GetEntityTypes())
        {
            if (et.HasSharedClrType) continue; // property-bag entities have no stable CLR type
            var table = et.GetTableName();
            if (table is null) continue;
            var schema = et.GetSchema() ?? model.GetDefaultSchema();
            var store = StoreObjectIdentifier.Table(table, schema);
            var columns = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in et.GetProperties())
            {
                if (p.PropertyInfo is null) continue;
                if (p.GetColumnName(store) is { } col) columns[p.Name] = col;
            }
            var fks = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var nav in et.GetNavigations())
            {
                if (!nav.IsOnDependent || nav.ForeignKey.Properties.Count != 1) continue;
                if (nav.ForeignKey.Properties[0].GetColumnName(store) is { } fk) fks[nav.Name] = fk;
            }
            result[et.ClrType] = new EntityNaming
            {
                Table = table, Schema = schema, ColumnByProperty = columns, ForeignKeyColumnByNavigation = fks,
            };
        }
        return result;
    }
}
