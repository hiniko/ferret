using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Operations;

internal sealed class DropSidecarTableOperation : MigrationOperation
{
    public required string SidecarTable { get; init; }
    public string? SidecarSchema { get; init; }
    public string? SourceTable { get; init; }
    public string? SourceSchema { get; init; }
}
