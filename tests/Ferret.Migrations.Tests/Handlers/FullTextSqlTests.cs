using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace Ferret.Migrations.Tests.Handlers;

public class FullTextSqlTests
{
    private static FullTextGroup Group(string name = "default") => new()
    {
        Name = name,
        FullTextConfig = "english",
        Reindex = ReindexMode.Inline,
        Properties = new[]
        {
            new FullTextGroupProperty
            {
                PropertyName = "Title",
                ColumnName = "title",
                Weight = FullTextWeightBucket.A,
                FullTextConfigOverride = null,
            },
        },
    };

    private static FullTextGroup Group(ReindexMode mode) => new()
    {
        Name = "content",
        FullTextConfig = "english",
        Reindex = mode,
        Properties = new[]
        {
            new FullTextGroupProperty
            {
                PropertyName = "Title",
                ColumnName = "title",
                Weight = FullTextWeightBucket.A,
                FullTextConfigOverride = null,
            },
        },
    };

    private static string Emit(MigrationOperation op, string ferretSchema = "public") =>
        string.Concat(FerretSql.Render(op, ferretSchema).Select(s => s.Sql));

    private static JoinPath DirectOneToMany() => new()
    {
        Hops =
        [
            new JoinHop
            {
                TableName = "comments", TableAlias = "c1",
                ForeignKeyColumn = "article_id", EntityType = typeof(object),
                Cardinality = JoinCardinality.OneToMany, ForeignKeyOwningSide = false,
            },
        ],
    };

    private static CreateJoinedTableTriggerOperation CreateJoinedOp() => new()
    {
        Entity = "Article",
        SidecarTable = "articles_search", SidecarSchema = null,
        SourceTable = "articles", SourceSchema = null,
        IdColumn = "id",
        JoinedTable = "comments", JoinedSchema = null,
        GroupName = "content",
        JoinPath = DirectOneToMany(),
    };

    [Fact]
    public void CreateJoinedTableTrigger_emits_enqueue_trigger_sql()
    {
        var output = Emit(CreateJoinedOp());
        output.Should().Contain("CREATE OR REPLACE FUNCTION \"articles__comments_ct\"");
        output.Should().Contain("CREATE OR REPLACE TRIGGER \"articles__comments_ct_t\"");
        output.Should().Contain("ON \"comments\"");
        output.Should().Contain("AFTER INSERT OR UPDATE OR DELETE");
        output.Should().Contain("INSERT INTO \"public\".\"ferret_reindex_jobs\"");
        output.Should().Contain("'public.articles'");
        output.Should().Contain("'content'");
    }

    [Fact]
    public void CreateJoinedTableTrigger_includes_joined_schema_in_names()
    {
        var op = new CreateJoinedTableTriggerOperation
        {
            Entity = "Article",
            SidecarTable = "articles_search", SidecarSchema = null,
            SourceTable = "articles", SourceSchema = null,
            IdColumn = "id",
            JoinedTable = "comments", JoinedSchema = "social",
            GroupName = "content",
            JoinPath = DirectOneToMany(),
        };

        var output = Emit(op);

        // schema is folded into the deterministic trigger/function name so two
        // same-named tables in different schemas do not collide.
        output.Should().Contain("CREATE OR REPLACE FUNCTION \"articles__social_comments_ct\"");
        output.Should().Contain("CREATE OR REPLACE TRIGGER \"articles__social_comments_ct_t\"");
        output.Should().Contain("ON \"social\".\"comments\"");
    }

    [Fact]
    public void DropJoinedTableTrigger_emits_drop_trigger_and_function()
    {
        var output = Emit(new DropJoinedTableTriggerOperation
        {
            Entity = "Article",
            SidecarTable = "articles_search", SidecarSchema = null,
            SourceTable = "articles", SourceSchema = null,
            IdColumn = "id",
            JoinedTable = "comments", JoinedSchema = null,
        });
        output.Should().Contain("DROP TRIGGER IF EXISTS \"articles__comments_ct_t\" ON \"comments\"");
        output.Should().Contain("DROP FUNCTION IF EXISTS \"articles__comments_ct\"");
    }

    [Fact]
    public void EnsureSidecarTable_emits_sql_block()
    {
        var output = Emit(new EnsureSidecarTableOperation
        {
            SidecarTable = "products_search", SidecarSchema = null,
            SourceTable = "products", SourceSchema = null,
            IdColumn = "id", IdColumnType = "uuid",
        });
        output.Should().Contain("CREATE TABLE IF NOT EXISTS \"products_search\"");
    }

    [Fact]
    public void EnsureSidecarTable_composite_emits_multi_column_pk_and_fk()
    {
        var output = Emit(new EnsureSidecarTableOperation
        {
            SidecarTable = "tenant_docs_search", SidecarSchema = null,
            SourceTable = "tenant_docs", SourceSchema = null,
            IdColumn = "tenant_id", IdColumnType = "uuid",
            KeyParts =
            [
                new EnsureSidecarTableOperation.KeyPart { ColumnName = "tenant_id", ColumnType = "uuid" },
                new EnsureSidecarTableOperation.KeyPart { ColumnName = "id", ColumnType = "bigint" },
            ],
        });
        output.Should().Contain("PRIMARY KEY (\"tenant_id\", \"id\")");
        output.Should().Contain("FOREIGN KEY (\"tenant_id\", \"id\") REFERENCES \"tenant_docs\" (\"tenant_id\", \"id\")");
    }

    [Fact]
    public void Create_composite_emits_multi_column_on_conflict_and_backfill()
    {
        var g = Group(ReindexMode.Inline);
        var output = Emit(new CreateFullTextGroupOperation
        {
            Entity = "TenantDoc",
            SidecarTable = "tenant_docs_search", SidecarSchema = null,
            SourceTable = "tenant_docs", SourceSchema = null,
            IdColumn = "tenant_id",
            KeyColumns = ["tenant_id", "id"],
            ColumnSuffix = "_tsv",
            Group = g, AllGroupsAfter = new[] { g }, ReindexMode = ReindexMode.Inline,
        });
        output.Should().Contain("ON CONFLICT (\"tenant_id\", \"id\") DO UPDATE SET");
        output.Should().Contain("INSERT INTO \"tenant_docs_search\" (\"tenant_id\", \"id\"");
    }

    [Fact]
    public void Create_inline_emits_column_index_trigger_and_backfill()
    {
        var g = Group(ReindexMode.Inline);
        var output = Emit(new CreateFullTextGroupOperation
        {
            Entity = "Product",
            SidecarTable = "products_search", SidecarSchema = null,
            SourceTable = "products", SourceSchema = null,
            IdColumn = "id", ColumnSuffix = "_tsv",
            Group = g, AllGroupsAfter = new[] { g }, ReindexMode = ReindexMode.Inline,
        });
        output.Should().Contain("ADD COLUMN IF NOT EXISTS \"content_tsv\" tsvector");
        output.Should().Contain("CREATE INDEX IF NOT EXISTS \"ix_products_search_content_tsv_gin\"");
        output.Should().Contain("CREATE OR REPLACE FUNCTION \"products_search_sync\"");
        output.Should().Contain("INSERT INTO \"products_search\"");
        output.Should().Contain("FROM \"products\"");
        output.Should().NotContain("ferret_reindex_jobs");
    }

    [Fact]
    public void Create_concurrent_skips_backfill_and_enqueues_job()
    {
        var g = Group(ReindexMode.Concurrent);
        var output = Emit(new CreateFullTextGroupOperation
        {
            Entity = "Product",
            SidecarTable = "products_search", SidecarSchema = null,
            SourceTable = "products", SourceSchema = null,
            IdColumn = "id", ColumnSuffix = "_tsv",
            Group = g, AllGroupsAfter = new[] { g }, ReindexMode = ReindexMode.Concurrent,
            ConcurrentBatchSize = 5000,
        });
        output.Should().Contain("ADD COLUMN IF NOT EXISTS \"content_tsv\"");
        output.Should().Contain("ferret_reindex_jobs");
        output.Should().Contain("'public.products'");
        // The Inline backfill INSERT...SELECT FROM "products" should NOT appear:
        output.Should().NotContain("FROM \"products\"\n");
    }

    [Fact]
    public void Create_deferred_skips_backfill_and_skips_enqueue()
    {
        var g = Group(ReindexMode.Deferred);
        var output = Emit(new CreateFullTextGroupOperation
        {
            Entity = "Product",
            SidecarTable = "products_search", SidecarSchema = null,
            SourceTable = "products", SourceSchema = null,
            IdColumn = "id", ColumnSuffix = "_tsv",
            Group = g, AllGroupsAfter = new[] { g }, ReindexMode = ReindexMode.Deferred,
        });
        output.Should().NotContain("FROM \"products\"");
        output.Should().NotContain("ferret_reindex_jobs");
    }

    [Fact]
    public void Drop_emits_index_column_drops_then_rebuilds_trigger()
    {
        var output = Emit(new DropFullTextGroupOperation
        {
            SidecarTable = "products_search", SidecarSchema = null,
            SourceTable = "products", SourceSchema = null,
            IdColumn = "id", ColumnSuffix = "_tsv",
            GroupName = "content", AllGroupsAfter = Array.Empty<FullTextGroup>(),
        });
        output.Should().Contain("DROP INDEX IF EXISTS \"ix_products_search_content_tsv_gin\"");
        output.Should().Contain("DROP COLUMN IF EXISTS \"content_tsv\"");
        output.Should().Contain("DROP TRIGGER IF EXISTS \"products_search_sync_t\"");
    }

    [Fact]
    public void Alter_rebuilds_trigger_and_backfills_when_inline()
    {
        var group = Group();
        var op = new AlterFullTextGroupOperation
        {
            Entity = "articles",
            SidecarTable = "articles_search",
            SidecarSchema = null,
            SourceTable = "articles",
            SourceSchema = null,
            IdColumn = "id",
            ColumnSuffix = "_tsv",
            Group = group,
            AllGroupsAfter = new[] { group },
            ReindexMode = ReindexMode.Inline,
        };

        var output = Emit(op);

        output.Should().Contain("CREATE OR REPLACE FUNCTION");
        output.Should().Contain("CREATE OR REPLACE TRIGGER");
        output.Should().Contain("FROM \"articles\"");
        output.Should().NotContain("ADD COLUMN IF NOT EXISTS");
        output.Should().NotContain("CREATE INDEX IF NOT EXISTS");
    }

    [Fact]
    public void DropSidecarTable_with_source_drops_sync_trigger_then_table()
    {
        var op = new DropSidecarTableOperation
        {
            SidecarTable = "articles_search", SourceTable = "articles",
        };
        var output = Emit(op);
        output.Should().Contain("DROP TRIGGER IF EXISTS \"articles_search_sync_t\" ON \"articles\"");
        output.Should().Contain("DROP FUNCTION IF EXISTS \"articles_search_sync\"()");
        output.Should().Contain("DROP TABLE IF EXISTS \"articles_search\";");
        output.IndexOf("DROP TRIGGER", StringComparison.Ordinal)
            .Should().BeLessThan(output.IndexOf("DROP TABLE", StringComparison.Ordinal));
        FerretSql.Render(op, "public").Should().OnlyContain(s => !s.SuppressTransaction);
    }

    [Fact]
    public void DropSidecarTable_without_source_drops_only_table()
    {
        var ops = FerretSql.Render(new DropSidecarTableOperation { SidecarTable = "varticles_vec" }, "public");
        ops.Should().ContainSingle().Which.Sql.Should().Be("DROP TABLE IF EXISTS \"varticles_vec\";\n");
    }

    [Fact]
    public void Concurrent_reindex_job_entity_matches_runtime_identity_source_table()
    {
        // ReindexRunner resolves jobs by schema.table (ReindexJobIdentity), so migrations enqueue the source table, not the CLR name.
        var g = Group(ReindexMode.Concurrent);
        var create = Emit(new CreateFullTextGroupOperation
        {
            Entity = "Ns.Article", SidecarTable = "articles_search", SourceTable = "articles",
            IdColumn = "id", ColumnSuffix = "_tsv", Group = g, AllGroupsAfter = new[] { g },
            ReindexMode = ReindexMode.Concurrent,
        });
        create.Should().Contain("VALUES ('public.articles', 'content'").And.NotContain("Ns.Article");
        var joined = Emit(CreateJoinedOp());
        joined.Should().Contain("'public.articles'").And.NotContain("'Article'");
    }

    [Fact]
    public void Ferret_objects_follow_schemas()
    {
        var path = new JoinPath
        {
            Hops =
            [
                new JoinHop
                {
                    TableName = "tags", Schema = "traffic", TableAlias = "t1",
                    ForeignKeyColumn = "campaign_id", EntityType = typeof(object),
                    Cardinality = JoinCardinality.OneToMany, ForeignKeyOwningSide = false,
                },
            ],
        };
        var joined = Emit(new CreateJoinedTableTriggerOperation
        {
            Entity = "traffic.campaigns",
            SidecarTable = "campaigns_search", SidecarSchema = "traffic",
            SourceTable = "campaigns", SourceSchema = "traffic",
            IdColumn = "id",
            JoinedTable = "tags", JoinedSchema = "traffic",
            GroupName = "content",
            JoinPath = path,
        }, "ferret_meta");
        var g = Group(ReindexMode.Concurrent);
        var create = Emit(new CreateFullTextGroupOperation
        {
            Entity = "traffic.campaigns", SidecarTable = "campaigns_search", SidecarSchema = "traffic",
            SourceTable = "campaigns", SourceSchema = "traffic",
            IdColumn = "id", ColumnSuffix = "_tsv", Group = g, AllGroupsAfter = [g],
            ReindexMode = ReindexMode.Concurrent,
        }, "ferret_meta");
        var drop = Emit(new DropFullTextGroupOperation
        {
            SidecarTable = "campaigns_search", SidecarSchema = "traffic",
            SourceTable = "campaigns", SourceSchema = "traffic",
            IdColumn = "id", ColumnSuffix = "_tsv", GroupName = "content", AllGroupsAfter = [],
        }, "ferret_meta");
        var dropJoined = Emit(new DropJoinedTableTriggerOperation
        {
            Entity = "traffic.campaigns",
            SidecarTable = "campaigns_search", SidecarSchema = "traffic",
            SourceTable = "campaigns", SourceSchema = "traffic",
            IdColumn = "id",
            JoinedTable = "tags", JoinedSchema = "traffic",
        }, "ferret_meta");

        foreach (var sql in new[] { joined, create })
        {
            sql.Should().Contain("FUNCTION \"traffic\".");
            sql.Should().Contain("INSERT INTO \"ferret_meta\".\"ferret_reindex_jobs\"");
            sql.Should().Contain("'traffic.campaigns'");
            sql.Should().NotContain("\"public\".");
        }
        drop.Should().Contain("DROP INDEX IF EXISTS \"traffic\".\"ix_campaigns_search_content_tsv_gin\"");
        dropJoined.Should().Contain("DROP FUNCTION IF EXISTS \"traffic\".\"campaigns__traffic_tags_ct\"()");
    }

    [Fact]
    public void Ferret_tables_are_created_in_FerretSchema()
    {
        Emit(new EnsureReindexJobsTableOperation(), "ferret_meta")
            .Should().Contain("CREATE TABLE IF NOT EXISTS \"ferret_meta\".\"ferret_reindex_jobs\"");
        Emit(new EnsureVectorVersionRegistryOperation(), "ferret_meta")
            .Should().Contain("CREATE TABLE IF NOT EXISTS \"ferret_meta\".\"ferret_vector_versions\"");
    }

    [Fact]
    public void CreateJoinedTableTrigger_inline_emits_statement_triggers_without_jobs_insert()
    {
        var path = new JoinPath { Hops = [DirectOneToMany().Hops[0] with { Sync = JoinSyncMode.Inline }] };
        var group = Group("content") with
        {
            Properties =
            [
                .. Group("content").Properties,
                new FullTextGroupProperty
                {
                    PropertyName = "Body", ColumnName = "body", Weight = FullTextWeightBucket.B, Join = path,
                },
            ],
        };
        var output = Emit(new CreateJoinedTableTriggerOperation
        {
            Entity = "Article",
            SidecarTable = "articles_search", SidecarSchema = null,
            SourceTable = "articles", SourceSchema = null,
            IdColumn = "id",
            JoinedTable = "comments", JoinedSchema = null,
            GroupName = "content",
            JoinPath = path,
            Sync = JoinSyncMode.Inline,
            KeyColumns = ["id"],
            ColumnSuffix = "_tsv",
            AllGroups = [group],
        });

        output.Should().Contain("CREATE OR REPLACE FUNCTION \"articles__comments_ct\"");
        output.Should().Contain("CREATE OR REPLACE TRIGGER \"articles__comments_ct_t_ins\"");
        output.Should().Contain("INSERT INTO \"articles_search\"");
        output.Should().NotContain("ferret_reindex_jobs");
    }

    [Fact]
    public void DropJoinedTableTrigger_inline_drops_statement_triggers()
    {
        var output = Emit(new DropJoinedTableTriggerOperation
        {
            Entity = "Article",
            SidecarTable = "articles_search", SidecarSchema = null,
            SourceTable = "articles", SourceSchema = null,
            IdColumn = "id",
            JoinedTable = "comments", JoinedSchema = null,
            Sync = JoinSyncMode.Inline,
        });

        output.Should().Contain("DROP TRIGGER IF EXISTS \"articles__comments_ct_t_del\" ON \"comments\"");
        output.Should().Contain("DROP FUNCTION IF EXISTS \"articles__comments_ct\"()");
    }
}
