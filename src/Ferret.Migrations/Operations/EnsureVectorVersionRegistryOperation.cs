using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Operations;

internal sealed class EnsureVectorVersionRegistryOperation : MigrationOperation
{
    public string? Schema { get; init; }
}
