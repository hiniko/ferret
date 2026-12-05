using Ferret.Abstractions;
using Ferret.Core.Backends.FullText;
using Ferret.Migrations.Tests.Scaffold;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.Tests.Handlers;

public class FerretMigrationsModelDifferTests
{
    private static readonly FullTextGroup Content = new()
    {
        Name = "content",
        FullTextConfig = "english",
        Reindex = ReindexMode.Inline,
        Properties =
        [
            new FullTextGroupProperty { PropertyName = "Title", ColumnName = "title", Weight = FullTextWeightBucket.A },
        ],
    };

    private static EnsureSidecarTableOperation Sidecar(string? sourceSchema = null) => new()
    {
        SidecarTable = "articles_search",
        SidecarSchema = sourceSchema,
        SourceTable = "articles",
        SourceSchema = sourceSchema,
        IdColumn = "id",
        IdColumnType = "uuid",
    };

    private static int IndexOfSql(IReadOnlyList<MigrationOperation> ops, string fragment) =>
        ops.ToList().FindIndex(o => o is SqlOperation s && s.Sql.Contains(fragment, StringComparison.Ordinal));

    [Fact]
    public void Ferret_drops_precede_core_DropTable()
    {
        var core = new MigrationOperation[] { new DropTableOperation { Name = "articles" } };
        var ferret = new MigrationOperation[]
        {
            new DropSidecarTableOperation { SidecarTable = "articles_search", SourceTable = "articles" },
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, ferret, "public", null).ToList();

        var dropTable = merged.FindIndex(o => o is DropTableOperation);
        var sqlIndices = merged.Select((o, i) => (o, i)).Where(x => x.o is SqlOperation).Select(x => x.i).ToList();
        sqlIndices.Should().NotBeEmpty().And.OnlyContain(i => i < dropTable);
    }

    [Fact]
    public void Setup_ops_precede_core()
    {
        var core = new MigrationOperation[] { new CreateTableOperation { Name = "articles" } };
        var ferret = new MigrationOperation[]
        {
            new EnsurePgTrgmExtensionOperation { ExtensionName = "pg_trgm" },
            new EnsureReindexJobsTableOperation(),
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, ferret, "public", null).ToList();

        var createTable = merged.FindIndex(o => o is CreateTableOperation);
        IndexOfSql(merged, "pg_trgm").Should().BeInRange(0, createTable - 1);
        IndexOfSql(merged, "ferret_reindex_jobs").Should().BeInRange(0, createTable - 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("traffic")]
    public void Sidecar_follows_its_source_CreateTable(string? schema)
    {
        var core = new MigrationOperation[]
        {
            new CreateTableOperation { Name = "widgets" },
            new CreateTableOperation { Name = "articles", Schema = schema },
            new AddColumnOperation { Table = "widgets", Name = "x", ClrType = typeof(int) },
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, [Sidecar(schema)], "public", null).ToList();

        var articles = merged.FindIndex(o => o is CreateTableOperation { Name: "articles" });
        IndexOfSql(merged, "articles_search").Should().Be(articles + 1);
    }

    [Fact]
    public void Sidecar_goes_before_core_when_source_not_created()
    {
        var core = new MigrationOperation[] { new AddColumnOperation { Table = "articles", Name = "x", ClrType = typeof(int) } };

        var merged = FerretMigrationsModelDiffer.Merge(core, [Sidecar()], "public", null);

        IndexOfSql(merged, "articles_search").Should().Be(0);
    }

    [Fact]
    public void Creates_follow_core()
    {
        var core = new MigrationOperation[]
        {
            new CreateTableOperation { Name = "articles" },
            new AddColumnOperation { Table = "articles", Name = "x", ClrType = typeof(int) },
        };
        var ferret = new MigrationOperation[]
        {
            new CreateSearchableIndexOperation
            {
                IndexName = "ix_articles_sku_gist_trgm", TableName = "articles", ColumnName = "sku",
                IndexSql = "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"ix_articles_sku_gist_trgm\" ON \"articles\" USING gist (sku gist_trgm_ops);",
            },
            new CreateFullTextGroupOperation
            {
                Entity = "Article", SidecarTable = "articles_search", SourceTable = "articles", IdColumn = "id",
                ColumnSuffix = "_tsv", Group = Content, AllGroupsAfter = [Content], ReindexMode = ReindexMode.Inline,
            },
            new CreateVectorIndexOperation
            {
                Entity = "Article", SidecarTable = "articles_vec", SourceTable = "articles", IdColumn = "id",
                ColumnSuffix = "_embedding", Group = new VectorGroup { Name = "emb", Dimensions = 8, Properties = [] },
                HnswM = 16, HnswEfConstruction = 64,
            },
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, ferret, "public", null).ToList();

        var lastCore = merged.FindIndex(o => o is AddColumnOperation);
        IndexOfSql(merged, "gist_trgm_ops").Should().BeGreaterThan(lastCore);
        IndexOfSql(merged, "content_tsv").Should().BeGreaterThan(lastCore);
        IndexOfSql(merged, "emb_embedding").Should().BeGreaterThan(lastCore);
        merged.Take(lastCore).Should().NotContain(o => o is SqlOperation);
    }

    [Fact]
    public void All_buckets_keep_relative_order_in_one_merge()
    {
        var core = new MigrationOperation[]
        {
            new DropTableOperation { Name = "old" },
            new CreateTableOperation { Name = "articles" },
            new AddColumnOperation { Table = "articles", Name = "x", ClrType = typeof(int) },
        };
        var ferret = new MigrationOperation[]
        {
            new CreateSearchableIndexOperation
            {
                IndexName = "ix_articles_sku_gist_trgm", TableName = "articles", ColumnName = "sku", IndexSql = "-- create-index",
            },
            Sidecar(),
            new OrphanSidecar().Op,
            new EnsurePgTrgmExtensionOperation { ExtensionName = "pg_trgm" },
            new DropSidecarTableOperation { SidecarTable = "gone_search", SourceTable = "gone" },
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, ferret, "public", null).ToList();

        var order = new[]
        {
            IndexOfSql(merged, "gone_search"),                       // drops
            IndexOfSql(merged, "pg_trgm\""),                         // setup
            IndexOfSql(merged, "orphans_search"),                    // side table whose source is not created here
            merged.FindIndex(o => o is DropTableOperation),          // core
            merged.FindIndex(o => o is CreateTableOperation),
            IndexOfSql(merged, "articles_search"),                   // side table spliced after its CreateTable
            merged.FindIndex(o => o is AddColumnOperation),
            IndexOfSql(merged, "-- create-index"),                   // creates
        };
        order.Should().NotContain(-1).And.BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Sidecar_in_other_schema_than_created_table_goes_to_orphan_bucket()
    {
        var core = new MigrationOperation[]
        {
            new CreateTableOperation { Name = "articles" },
            new AddColumnOperation { Table = "articles", Name = "x", ClrType = typeof(int) },
        };

        var merged = FerretMigrationsModelDiffer.Merge(core, [Sidecar("traffic")], "public", null).ToList();

        IndexOfSql(merged, "articles_search").Should().Be(0);
    }

    [Fact]
    public void Sidecar_follows_CreateTable_under_model_default_schema()
    {
        using var ctx = new DefaultSchemaContext(new DbContextOptionsBuilder<DefaultSchemaContext>()
            .UseNpgsql("Host=localhost;Database=ferret_test").Options);
        var differ = ScaffoldHarness.DesignServices(ctx).GetRequiredService<IMigrationsModelDiffer>();

        var ops = differ.GetDifferences(null, ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        var created = ops.ToList().FindIndex(o => o is CreateTableOperation { Name: "ds_articles" });
        created.Should().BeGreaterThanOrEqualTo(0);
        IndexOfSql(ops, "CREATE TABLE IF NOT EXISTS").Should().Be(created + 1);
    }

    [SearchableEntity(Table = "ds_articles")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class DefaultSchemaArticle
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";
    }

    private sealed class DefaultSchemaContext(DbContextOptions<DefaultSchemaContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder mb)
        {
            mb.Entity<DefaultSchemaArticle>().ToTable("ds_articles").HasKey(e => e.Id);
            mb.UseFerretSearchableAnnotations(
                EntityRegistry.Build([typeof(DefaultSchemaArticle)], new SnakeCaseNamingStrategy()),
                [new FullTextSearchBackend(new PostgresDialect(), new FullTextOptions())],
                new FullTextOptions());
            // After the annotation writer, as a consumer may: the side-table annotation then carries no schema.
            mb.HasDefaultSchema("traffic");
        }
    }

    private sealed class OrphanSidecar
    {
        public EnsureSidecarTableOperation Op { get; } = new()
        {
            SidecarTable = "orphans_search", SourceTable = "orphans", IdColumn = "id", IdColumnType = "uuid",
        };
    }

    [Fact]
    public void Other_wrapper_registered_before_ferret_still_runs() =>
        AssertBothWrappersRun(s =>
        {
            WrapWithTagging(s);
            s.AddFerretMigrations();
        });

    [Fact]
    public void Other_wrapper_registered_after_ferret_still_runs() =>
        AssertBothWrappersRun(s =>
        {
            s.AddFerretMigrations();
            WrapWithTagging(s);
        });

    [Fact]
    public void AddFerretMigrations_twice_emits_ferret_ops_once()
    {
        var ops = Differences(s =>
        {
            s.AddFerretMigrations();
            s.AddFerretMigrations();
        });

        ops.OfType<SqlOperation>().Count(o => o.Sql.Contains("ix_scaffold_articles_sku_gist_trgm", StringComparison.Ordinal))
            .Should().Be(1);
    }

    [Fact]
    public void HasDifferences_true_when_only_ferret_annotations_differ()
    {
        var source = SearchableMigrationOperationHandlerTests.ModelWithNameIndex(definition: null);
        var target = SearchableMigrationOperationHandlerTests.ModelWithNameIndex(SearchableMigrationOperationHandlerTests.NameIndex());

        new FerretMigrationsModelDiffer(new NoopDiffer()).HasDifferences(source, target).Should().BeTrue();
    }

    [Fact]
    public void HasDifferences_false_when_annotations_match()
    {
        var source = SearchableMigrationOperationHandlerTests.ModelWithNameIndex(SearchableMigrationOperationHandlerTests.NameIndex());
        var target = SearchableMigrationOperationHandlerTests.ModelWithNameIndex(SearchableMigrationOperationHandlerTests.NameIndex());

        new FerretMigrationsModelDiffer(new NoopDiffer()).HasDifferences(source, target).Should().BeFalse();
    }

    private static void AssertBothWrappersRun(Action<IServiceCollection> configure)
    {
        var ops = Differences(configure).OfType<SqlOperation>().ToList();

        ops.Should().Contain(o => o.Sql == TaggingDiffer.Tag);
        ops.Should().Contain(o => o.Sql.Contains("gist_trgm_ops", StringComparison.Ordinal));
    }

    private static IReadOnlyList<MigrationOperation> Differences(Action<IServiceCollection> configure)
    {
        using var ctx = new ScaffoldDbContext(new DbContextOptionsBuilder<ScaffoldDbContext>()
            .UseNpgsql("Host=localhost;Database=ferret_test").Options);
        var differ = ScaffoldHarness.DesignServices(ctx, configure).GetRequiredService<IMigrationsModelDiffer>();
        return differ.GetDifferences(null, ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel());
    }

    private static void WrapWithTagging(IServiceCollection services)
    {
        var d = services.Last(x => x.ServiceType == typeof(IMigrationsModelDiffer));
        services[services.IndexOf(d)] = ServiceDescriptor.Describe(
            typeof(IMigrationsModelDiffer),
            sp => new TaggingDiffer((IMigrationsModelDiffer)d.ImplementationFactory!(sp)),
            d.Lifetime);
    }

    private sealed class TaggingDiffer(IMigrationsModelDiffer inner) : IMigrationsModelDiffer
    {
        public const string Tag = "-- other wrapper";

        public bool HasDifferences(IRelationalModel? source, IRelationalModel? target) => inner.HasDifferences(source, target);

        public IReadOnlyList<MigrationOperation> GetDifferences(IRelationalModel? source, IRelationalModel? target) =>
            [.. inner.GetDifferences(source, target), new SqlOperation { Sql = Tag }];
    }
}
