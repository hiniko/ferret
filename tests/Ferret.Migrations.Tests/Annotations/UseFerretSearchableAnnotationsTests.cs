using System.Text.Json;
using Ferret.Abstractions;
using Ferret.Core.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.Migrations.Tests.Annotations;

public class UseFerretSearchableAnnotationsTests
{
    [SearchableEntity(Table = "widgets")]
    public sealed class Widget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
        [Searchable] public string Sku { get; init; } = "";
    }

    private sealed class WidgetContext : DbContext
    {
        public WidgetContext(DbContextOptions<WidgetContext> opts) : base(opts) { }
        public DbSet<Widget> Widgets => Set<Widget>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var registry = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
            var backends = new ISearchBackend[]
            {
                new TrigramSearchBackend(new PostgresDialect(), new TrigramOptions()),
            };
            modelBuilder.UseFerretSearchableAnnotations(registry, backends);
        }
    }

    private static IModel BuildModel()
    {
        var opts = new DbContextOptionsBuilder<WidgetContext>()
            .UseNpgsql("Host=localhost;Database=ferret_test")
            .Options;
        using var ctx = new WidgetContext(opts);
        return ctx.Model;
    }

    [Fact]
    public void Writes_searchable_index_annotation_per_searchable_property()
    {
        var model = BuildModel();
        var entity = model.FindEntityType(typeof(Widget))!;

        foreach (var name in new[] { "Name", "Sku" })
        {
            var prop = entity.FindProperty(name)!;
            var annotation = prop.FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1);
            annotation.Should().NotBeNull($"property {name} should carry the searchable annotation");
            annotation!.Value.Should().BeOfType<string>();
            var json = (string)annotation.Value!;
            json.Should().Contain("\"IndexSql\"").And.Contain("gist_trgm_ops");
        }
    }

    [Fact]
    public void Aggregates_required_extensions_at_model_root()
    {
        var model = BuildModel();
        var annotation = model.FindAnnotation(SearchableAnnotationKeys.RequiredExtensionsV1);
        annotation.Should().NotBeNull();
        var extensions = JsonSerializer.Deserialize<string[]>((string)annotation!.Value!);
        extensions.Should().BeEquivalentTo(["pg_trgm"]);
    }

    [Fact]
    public void Throws_when_no_backend_handles_a_searchable_property()
    {
        var registry = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        var modelBuilder = new ModelBuilder();
        modelBuilder.Entity<Widget>();

        Action act = () => modelBuilder.UseFerretSearchableAnnotations(
            registry,
            backends: Array.Empty<ISearchBackend>());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*no backend*");
    }

    private sealed class WidgetContextDefaultOverload : DbContext
    {
        public WidgetContextDefaultOverload(DbContextOptions<WidgetContextDefaultOverload> opts) : base(opts) { }
        public DbSet<Widget> Widgets => Set<Widget>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var registry = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
            modelBuilder.UseFerretSearchableAnnotations(registry);
        }
    }

    private static IModel BuildModelDefaultOverload()
    {
        var opts = new DbContextOptionsBuilder<WidgetContextDefaultOverload>()
            .UseNpgsql("Host=localhost;Database=ferret_test")
            .Options;
        using var ctx = new WidgetContextDefaultOverload(opts);
        return ctx.Model;
    }

    [Fact]
    public void Default_overload_uses_trigram_backend_with_default_options()
    {
        var model = BuildModelDefaultOverload();
        var annotation = model
            .FindEntityType(typeof(Widget))!
            .FindProperty("Name")!
            .FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1);
        annotation.Should().NotBeNull();
        ((string)annotation!.Value!).Should().Contain("gist_trgm_ops");
    }

    private sealed class WidgetContextAssemblyOverload : DbContext
    {
        public WidgetContextAssemblyOverload(DbContextOptions<WidgetContextAssemblyOverload> opts) : base(opts) { }
        public DbSet<Widget> Widgets => Set<Widget>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.UseFerretSearchableAnnotations(typeof(Widget).Assembly);
        }
    }

    private static IModel BuildModelAssemblyOverload()
    {
        var opts = new DbContextOptionsBuilder<WidgetContextAssemblyOverload>()
            .UseNpgsql("Host=localhost;Database=ferret_test")
            .Options;
        using var ctx = new WidgetContextAssemblyOverload(opts);
        return ctx.Model;
    }

    [Fact]
    public void Assembly_scan_overload_discovers_FerretEntity_types()
    {
        var model = BuildModelAssemblyOverload();
        var annotation = model
            .FindEntityType(typeof(Widget))!
            .FindProperty("Name")!
            .FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1);
        annotation.Should().NotBeNull();
    }

    [SearchableEntity(Table = "w")]
    public sealed class TrafficWidget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Name { get; init; } = "";
    }

    private static SearchIndexDefinition TrigramDefinition<T>(Action<ModelBuilder> map, string property = "Name")
        where T : class
    {
        var modelBuilder = new ModelBuilder();
        map(modelBuilder);
        modelBuilder.Entity<T>().Property<string>(property);
        var registry = EntityRegistry.Build([typeof(T)], new SnakeCaseNamingStrategy());
        modelBuilder.UseFerretSearchableAnnotations(
            registry, [new TrigramSearchBackend(new PostgresDialect(), new TrigramOptions())]);
        var json = (string)modelBuilder.Model.FindEntityType(typeof(T))!.FindProperty(property)!
            .FindAnnotation(SearchableAnnotationKeys.SearchableIndexV1)!.Value!;
        return JsonSerializer.Deserialize<SearchIndexDefinition>(json)!;
    }

    [Fact]
    public void Trigram_index_is_schema_qualified()
    {
        var traffic = TrigramDefinition<TrafficWidget>(mb => mb.Entity<TrafficWidget>().ToTable("w", "traffic").HasKey(w => w.Id));
        traffic.Schema.Should().Be("traffic");
        traffic.IndexName.Should().Be("ix_w_name_gist_trgm");
        traffic.IndexSql.Should().Contain("ON \"traffic\".\"w\" USING gist");

        var plain = TrigramDefinition<TrafficWidget>(mb => mb.Entity<TrafficWidget>().ToTable("w").HasKey(w => w.Id));
        plain.Schema.Should().BeNull();
        plain.IndexSql.Should().Be(
            "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"ix_w_name_gist_trgm\" ON \"w\" USING gist ((\"name\"::text) gist_trgm_ops);");
    }

    [Fact]
    public void Schema_name_containing_the_placeholder_is_not_rewritten()
    {
        // The index SQL starts with the "TBD" placeholder table; a schema containing it must survive.
        var def = TrigramDefinition<TrafficWidget>(mb => mb.Entity<TrafficWidget>().ToTable("w", "TBD_traffic").HasKey(w => w.Id));
        def.IndexSql.Should().Contain("ON \"TBD_traffic\".\"w\" USING gist");
    }

    [Fact]
    public void Trigram_definition_without_schema_serializes_as_before()
    {
        // 0.2.x snapshots hold this JSON verbatim; a null Schema must not add a key to it.
        var plain = TrigramDefinition<TrafficWidget>(mb => mb.Entity<TrafficWidget>().ToTable("w").HasKey(w => w.Id));
        JsonSerializer.Serialize(plain).Should().NotContain("Schema");
    }

    private static object? FerretSchemaAnnotation(Action<FerretOptions> configure)
    {
        var services = new ServiceCollection()
            .AddFerret(o => configure(o.ScanAssembly(typeof(TrafficWidget).Assembly).UseTrigramSearch()))
            .BuildServiceProvider();
        var modelBuilder = new ModelBuilder();
        modelBuilder.Entity<TrafficWidget>().ToTable("w").HasKey(w => w.Id);
        modelBuilder.UseFerretSearchableAnnotations(services, typeof(TrafficWidget).Assembly);
        return modelBuilder.Model.FindAnnotation(SearchableAnnotationKeys.FerretSchemaV1)?.Value;
    }

    [Fact]
    public void FerretSchema_annotation_written_from_DI()
    {
        SearchableAnnotationKeys.FerretSchemaV1.Should().Be("Ferret:FerretSchema:v1");
        FerretSchemaAnnotation(o => o.UseFerretSchema("ferret_meta")).Should().Be("ferret_meta");
        FerretSchemaAnnotation(_ => { }).Should().BeNull();
    }
}
