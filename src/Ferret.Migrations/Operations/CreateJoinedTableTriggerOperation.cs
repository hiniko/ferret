using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Operations;

internal sealed class CreateJoinedTableTriggerOperation : MigrationOperation
{
    public required string Entity { get; init; }
    public required string SidecarTable { get; init; }
    public string? SidecarSchema { get; init; }
    public required string SourceTable { get; init; }
    public string? SourceSchema { get; init; }
    public required string IdColumn { get; init; }
    public required string JoinedTable { get; init; }
    public string? JoinedSchema { get; init; }
    public required string GroupName { get; init; }
    public required JoinPath JoinPath { get; init; }
    public JoinSyncMode Sync { get; init; }

    // Inline only: the inline trigger recomputes every group with the per-owner reindex SQL.
    public IReadOnlyList<string> KeyColumns { get; init; } = [];
    public string ColumnSuffix { get; init; } = "";
    public IReadOnlyList<FullTextGroup> AllGroups { get; init; } = [];
}
