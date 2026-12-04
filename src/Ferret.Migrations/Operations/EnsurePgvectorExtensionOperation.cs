using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Ferret.Migrations.Operations;

internal sealed class EnsurePgvectorExtensionOperation : MigrationOperation
{
    public string ExtensionName { get; init; } = "vector";
}
