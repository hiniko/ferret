using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Handlers;

/// <summary>
/// Wraps EF's <see cref="IMigrationsModelDiffer"/> and splices Ferret's DDL, rendered as
/// <see cref="SqlOperation"/>s, into the operations EF produces.
/// </summary>
internal sealed class FerretMigrationsModelDiffer(IMigrationsModelDiffer inner) : IMigrationsModelDiffer
{
    public bool HasDifferences(IRelationalModel? source, IRelationalModel? target) =>
        inner.HasDifferences(source, target) || FerretOperations(source, target).Count > 0;

    public IReadOnlyList<MigrationOperation> GetDifferences(IRelationalModel? source, IRelationalModel? target) =>
        Merge(inner.GetDifferences(source, target), FerretOperations(source, target),
            FerretMigrationKeys.FerretSchema(target, source), target?.Model.GetDefaultSchema());

    internal static IReadOnlyList<MigrationOperation> FerretOperations(IRelationalModel? source, IRelationalModel? target)
    {
        var ops = new List<MigrationOperation>(new SearchableMigrationOperationHandler().GetOperations(source, target, []));
        // The vector stage sees the searchable ops so the jobs table / extension are not emitted twice.
        ops.AddRange(new VectorMigrationOperationHandler().GetOperations(source, target, ops));
        return ops;
    }

    internal static IReadOnlyList<MigrationOperation> Merge(
        IReadOnlyList<MigrationOperation> core,
        IReadOnlyList<MigrationOperation> ferret,
        string ferretSchema,
        string? modelDefaultSchema)
    {
        if (ferret.Count == 0) return core;

        var drops = new List<MigrationOperation>();
        var setup = new List<MigrationOperation>();
        var sidecars = new List<(MigrationOperation Op, string Key)>();
        var creates = new List<MigrationOperation>();
        foreach (var op in ferret)
        {
            switch (op)
            {
                case DropSearchableIndexOperation or DropFullTextGroupOperation or DropJoinedTableTriggerOperation
                    or DropVectorIndexOperation or DropSidecarTableOperation:
                    drops.Add(op);
                    break;
                case EnsurePgTrgmExtensionOperation or EnsurePgvectorExtensionOperation
                    or EnsureReindexJobsTableOperation or EnsureVectorVersionRegistryOperation:
                    setup.Add(op);
                    break;
                case EnsureSidecarTableOperation s:
                    sidecars.Add((op, FerretMigrationKeys.Table(s.SourceSchema, modelDefaultSchema, s.SourceTable)));
                    break;
                case EnsureVectorSidecarTableOperation v:
                    sidecars.Add((op, FerretMigrationKeys.Table(v.SourceSchema, modelDefaultSchema, v.SourceTable)));
                    break;
                default:
                    creates.Add(op);
                    break;
            }
        }

        var created = core.OfType<CreateTableOperation>().Select(Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<MigrationOperation>();
        drops.ForEach(Render);
        setup.ForEach(Render);
        sidecars.Where(s => !created.Contains(s.Key)).Select(s => s.Op).ToList().ForEach(Render);
        foreach (var op in core)
        {
            result.Add(op);
            if (op is CreateTableOperation table)
                sidecars.Where(s => s.Key == Key(table)).Select(s => s.Op).ToList().ForEach(Render);
        }
        creates.ForEach(Render);
        return result;

        void Render(MigrationOperation op) => result.AddRange(FerretSql.Render(op, ferretSchema));
        string Key(CreateTableOperation t) => FerretMigrationKeys.Table(t.Schema, modelDefaultSchema, t.Name);
    }
}
