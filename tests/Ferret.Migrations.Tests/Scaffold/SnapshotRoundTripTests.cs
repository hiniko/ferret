using Ferret.Migrations.Annotations;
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
    public void First_snapshot_has_each_annotation_once_per_owner()
    {
        using var ctx = NewContext();
        var code = ScaffoldHarness.Scaffold(ScaffoldHarness.DesignServices(ctx)).SnapshotCode;
        // Owners: SearchableIndex 1 (ScaffoldArticle.Sku); FullText 2 (Article, Note); Vector 1 (Doc); extensions 1 (model-level).
        Count(code, "Ferret:SearchableIndex:v1").Should().Be(1);
        Count(code, "Ferret:FullText:Groups:v1").Should().Be(2);
        Count(code, "Ferret:Vector:Groups:v1").Should().Be(1);
        Count(code, "Ferret:RequiredExtensions:v1").Should().Be(1);
    }

    private static int Count(string haystack, string needle) =>
        haystack.Split(needle).Length - 1;

    // EF entity names for nested CLR types use '.', ClrType.FullName uses '+': the snapshot must still diff empty.
    [Fact]
    public void Second_migration_with_nested_entities_is_empty()
    {
        using var ctx = new NestedScaffoldDbContext(
            new DbContextOptionsBuilder<NestedScaffoldDbContext>().UseNpgsql("Host=localhost;Database=ferret_test").Options);
        var design = ScaffoldHarness.DesignServices(ctx);
        var scaffolded = ScaffoldHarness.Scaffold(design);
        // Guard against passing vacuously: the snapshot must actually carry the group annotations.
        scaffolded.SnapshotCode.Split(SearchableAnnotationKeys.FullTextGroupsV1).Should().HaveCount(2);
        scaffolded.SnapshotCode.Split(SearchableAnnotationKeys.VectorGroupsV1).Should().HaveCount(2);
        var snapshotModel = ScaffoldHarness.CompileSnapshot(design, scaffolded);
        var differ = design.GetRequiredService<IMigrationsModelDiffer>();
        var source = snapshotModel.GetRelationalModel();
        var target = ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        differ.GetDifferences(source, target).Should().BeEmpty();
        differ.HasDifferences(source, target).Should().BeFalse();
    }

    // Renaming or moving a searchable class keeps its table, so the side table must survive:
    // a drop + recreate would lose embeddings and force a full-text rebuild.
    [Fact]
    public void Renaming_entity_classes_on_the_same_tables_is_empty()
    {
        using var before = new NestedScaffoldDbContext(
            new DbContextOptionsBuilder<NestedScaffoldDbContext>().UseNpgsql("Host=localhost;Database=ferret_test").Options);
        var beforeDesign = ScaffoldHarness.DesignServices(before);
        var snapshotModel = ScaffoldHarness.CompileSnapshot(beforeDesign, ScaffoldHarness.Scaffold(beforeDesign));

        using var after = new RenamedScaffoldDbContext(
            new DbContextOptionsBuilder<RenamedScaffoldDbContext>().UseNpgsql("Host=localhost;Database=ferret_test").Options);
        var design = ScaffoldHarness.DesignServices(after);
        var differ = design.GetRequiredService<IMigrationsModelDiffer>();
        var source = snapshotModel.GetRelationalModel();
        var target = after.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        target.Model.GetEntityTypes().Select(e => e.Name)
            .Should().NotIntersectWith(source.Model.GetEntityTypes().Select(e => e.Name));

        differ.GetDifferences(source, target).Should().BeEmpty();
    }

    // 0.1.x's SearchableSnapshotHandler (ExtensibleMigrations) appended a second copy of every Ferret
    // annotation to BuildModel, keyed by ClrType.FullName. Upgrading must not turn that into a diff.
    [Fact]
    public void Snapshot_from_0_1_x_with_duplicate_annotation_lines_is_empty()
    {
        using var ctx = NewContext();
        var design = ScaffoldHarness.DesignServices(ctx);
        var scaffolded = ScaffoldHarness.Scaffold(design);
        var model = ctx.GetService<IDesignTimeModel>().Model;
        const string end = "#pragma warning restore 612, 618";
        scaffolded.SnapshotCode.Should().Contain(end);
        var legacy = scaffolded.SnapshotCode.Replace(end, string.Join("\n", LegacyLines(model)) + "\n" + end);
        legacy.Should().Contain("modelBuilder.Entity(\"Ferret.Migrations.Tests.Scaffold.ScaffoldArticle\", b => b.HasAnnotation(");

        var snapshotModel = ScaffoldHarness.CompileSnapshot(design, scaffolded, legacy);
        var differ = design.GetRequiredService<IMigrationsModelDiffer>();

        differ.GetDifferences(snapshotModel.GetRelationalModel(), model.GetRelationalModel()).Should().BeEmpty();
    }

    // Mirrors the lines 0.1.x's SearchableSnapshotHandler.GenerateSnapshot wrote (git 4230316).
    private static IEnumerable<string> LegacyLines(IModel model)
    {
        static string Raw(object? v) => "\"\"\"" + v + "\"\"\"";
        yield return $"modelBuilder.HasAnnotation(\"{SearchableAnnotationKeys.RequiredExtensionsV1}\", "
            + $"{Raw(model.FindAnnotation(SearchableAnnotationKeys.RequiredExtensionsV1)!.Value)});";
        foreach (var e in model.GetEntityTypes())
            foreach (var p in e.GetProperties())
                if (p.FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1) is { } a)
                    yield return $"modelBuilder.Entity(\"{e.ClrType.FullName}\", b => b.Property<{p.ClrType.FullName}>(\"{p.Name}\")"
                        + $".HasAnnotation(\"{a.Name}\", {Raw(a.Value)}));";
        foreach (var e in model.GetEntityTypes())
            if (e.FindAnnotation(SearchableAnnotationKeys.FullTextGroupsV1) is { } a)
                yield return $"modelBuilder.Entity(\"{e.ClrType.FullName}\", b => b.HasAnnotation(\"{a.Name}\", {Raw(a.Value)}));";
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
