using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Operations;

// Re-creates an owner sync function and trigger whose generated body changed between Ferret
// releases (see FullTextEntityGroupsDto.CurrentSyncRevision). No backfill.
internal sealed class RecreateSyncTriggerOperation : MigrationOperation
{
    public required string SidecarTable { get; init; }
    public string? SidecarSchema { get; init; }
    public required string SourceTable { get; init; }
    public string? SourceSchema { get; init; }
    public required IReadOnlyList<string> KeyColumns { get; init; }
    public required string ColumnSuffix { get; init; }
    public required IReadOnlyList<FullTextGroup> AllGroups { get; init; }
}
