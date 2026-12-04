using EntityFrameworkCore.ExtensibleMigrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Handlers;

[CustomMigrationHandler(Order = 100)]
public sealed class VectorCSharpHandler : ICSharpMigrationOperationHandler
{
    public bool CanHandle(MigrationOperation operation) => operation is
        EnsurePgvectorExtensionOperation or
        EnsureVectorVersionRegistryOperation or
        EnsureVectorSidecarTableOperation or
        CreateVectorIndexOperation or
        DropVectorIndexOperation;

    public OperationPhase Phase(MigrationOperation operation) => operation switch
    {
        EnsurePgvectorExtensionOperation => OperationPhase.BeforeCore,
        EnsureVectorVersionRegistryOperation => OperationPhase.BeforeCore,
        EnsureVectorSidecarTableOperation => OperationPhase.BeforeCore,
        DropVectorIndexOperation => OperationPhase.BeforeCore,
        CreateVectorIndexOperation => OperationPhase.AfterCore,
        _ => OperationPhase.AfterCore,
    };

    public void Generate(MigrationOperation operation, IndentedStringBuilder builder)
    {
        foreach (var s in FerretSql.Render(operation))
        {
            EmitSql(builder, s.Sql, s.SuppressTransaction);
        }
    }

    private static void EmitSql(IndentedStringBuilder builder, string sql, bool suppressTransaction)
    {
        builder.AppendLine();
        builder.Append("migrationBuilder.Sql(\"\"\"");
        builder.AppendLine();
        using (builder.Indent())
        {
            foreach (var line in sql.Split('\n'))
            {
                builder.AppendLine(line.TrimEnd('\r'));
            }
        }
        builder.Append("\"\"\"");
        if (suppressTransaction)
        {
            builder.Append(", suppressTransaction: true");
        }
        builder.AppendLine(");");
    }
}
