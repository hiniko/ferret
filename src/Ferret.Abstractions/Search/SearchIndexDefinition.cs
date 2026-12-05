using System.Text.Json.Serialization;

namespace Ferret.Abstractions.Search;

/// <summary>
/// Backend-supplied index definition. Used by <c>Ferret.Schema</c> to emit DDL and by
/// <c>Ferret.Migrations</c> to author EF migration operations.
/// </summary>
public sealed record SearchIndexDefinition
{
    public required string IndexName { get; init; }
    public required string TableName { get; init; }

    /// <summary>Schema of <see cref="TableName"/>, and so of the index; <c>null</c> means the search path.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] // keeps pre-0.3.0 snapshot annotations byte-identical
    public string? Schema { get; init; }
    public required string ColumnName { get; init; }
    public required string IndexSql { get; init; }
    public IReadOnlyList<string> RequiredExtensions { get; init; } = [];
}
