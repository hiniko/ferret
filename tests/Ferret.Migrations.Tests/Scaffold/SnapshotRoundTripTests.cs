using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.Tests.Scaffold;

public class SnapshotRoundTripTests
{
    private static ScaffoldDbContext NewContext() => new(
        new DbContextOptionsBuilder<ScaffoldDbContext>()
            .UseNpgsql("Host=localhost;Database=ferret_test").Options);

    [Fact]
    public void First_snapshot_carries_every_ferret_annotation()
    {
        using var ctx = NewContext();
        var code = ScaffoldHarness.Scaffold(ScaffoldHarness.DesignServices(ctx)).SnapshotCode;
        code.Should().Contain("Ferret:SearchableIndex:v1")
            .And.Contain("Ferret:FullText:Groups:v1")
            .And.Contain("Ferret:Vector:Groups:v1")
            .And.Contain("Ferret:RequiredExtensions:v1");
    }

    [Fact]
    public void Second_migration_with_no_model_change_is_empty()
    {
        using var ctx = NewContext();
        var design = ScaffoldHarness.DesignServices(ctx);
        var snapshotModel = ScaffoldHarness.CompileSnapshot(design, ScaffoldHarness.Scaffold(design));
        var differ = design.GetRequiredService<IMigrationsModelDiffer>();
        var source = snapshotModel.GetRelationalModel();
        var target = ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        differ.GetDifferences(source, target).Should().BeEmpty();
        differ.HasDifferences(source, target).Should().BeFalse();
    }
}
