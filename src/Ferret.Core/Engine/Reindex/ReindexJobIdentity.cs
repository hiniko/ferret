namespace Ferret.Core.Engine.Reindex;

/// <summary>
/// The only formatter of reindex-job and vector-registry entity identities: <c>schema.table</c>,
/// with a null schema meaning <c>public</c>. Shared with Ferret.Migrations and the CLI via IVT.
/// </summary>
internal static class ReindexJobIdentity
{
    public static string For(string? schema, string table) => $"{schema ?? "public"}.{table}";

    /// <summary>
    /// Fallback when no registered identity equals <paramref name="jobEntity"/>: a bare table name, or
    /// <c>anyschema.table</c>. Callers accept it only when exactly one registered model has the table.
    /// </summary>
    public static bool MatchesTable(string jobEntity, string table) =>
        jobEntity == table || jobEntity.EndsWith("." + table, StringComparison.Ordinal);
}
