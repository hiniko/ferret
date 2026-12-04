using Microsoft.EntityFrameworkCore.Metadata;

namespace Ferret.Migrations.Handlers;

/// <summary>
/// The one place migrations resolve a table's schema for diff keys and read the configured
/// <c>FerretSchema</c>, so the handlers and <see cref="FerretMigrationsModelDiffer"/> agree.
/// </summary>
internal static class FerretMigrationKeys
{
    public static string Table(string? schema, string? modelDefaultSchema, string table) =>
        $"{schema ?? modelDefaultSchema ?? "public"}.{table}";

    public static string FerretSchema(IRelationalModel? target, IRelationalModel? source) =>
        Read(target) ?? Read(source) ?? "public";

    private static string? Read(IRelationalModel? model) =>
        model?.Model.FindAnnotation(SearchableAnnotationKeys.FerretSchemaV1)?.Value as string;
}
