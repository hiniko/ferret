using EntityFrameworkCore.ExtensibleMigrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Handlers;

[CustomMigrationHandler(Order = 100)]
public sealed class SearchableCSharpHandler : ICSharpMigrationOperationHandler
{
    public bool CanHandle(MigrationOperation operation) =>
        operation is CreateSearchableIndexOperation
                  or DropSearchableIndexOperation
                  or EnsurePgTrgmExtensionOperation
                  or EnsureSidecarTableOperation
                  or EnsureReindexJobsTableOperation
                  or CreateFullTextGroupOperation
                  or AlterFullTextGroupOperation
                  or DropFullTextGroupOperation
                  or CreateJoinedTableTriggerOperation
                  or DropJoinedTableTriggerOperation
                  or DropSidecarTableOperation;

    public OperationPhase Phase(MigrationOperation operation) => operation switch
    {
        EnsurePgTrgmExtensionOperation => OperationPhase.BeforeCore,
        DropSearchableIndexOperation   => OperationPhase.BeforeCore,
        EnsureSidecarTableOperation    => OperationPhase.BeforeCore,
        EnsureReindexJobsTableOperation => OperationPhase.BeforeCore,
        DropFullTextGroupOperation     => OperationPhase.BeforeCore,
        DropJoinedTableTriggerOperation => OperationPhase.BeforeCore,
        DropSidecarTableOperation      => OperationPhase.BeforeCore,
        CreateSearchableIndexOperation => OperationPhase.AfterCore,
        CreateFullTextGroupOperation   => OperationPhase.AfterCore,
        AlterFullTextGroupOperation    => OperationPhase.AfterCore,
        CreateJoinedTableTriggerOperation => OperationPhase.AfterCore,
        _                              => OperationPhase.AfterCore,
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
