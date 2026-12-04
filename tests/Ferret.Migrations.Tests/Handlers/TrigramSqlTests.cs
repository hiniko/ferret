using FluentAssertions;

namespace Ferret.Migrations.Tests.Handlers;

public class TrigramSqlTests
{
    [Fact]
    public void Generate_create_emits_Sql_call_with_suppressTransaction()
    {
        var ops = FerretSql.Render(new CreateSearchableIndexOperation
        {
            IndexName = "ix_widgets_name_gist_trgm",
            TableName = "widgets",
            ColumnName = "name",
            IndexSql = "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"ix_widgets_name_gist_trgm\" ON \"widgets\" USING gist ((\"name\"::text) gist_trgm_ops);",
        }, "public");
        var output = string.Concat(ops.Select(s => s.Sql));
        ops.Should().OnlyContain(s => s.SuppressTransaction);
        output.Should().Contain("CREATE INDEX CONCURRENTLY IF NOT EXISTS");
        output.Should().Contain("gist_trgm_ops");
    }

    [Fact]
    public void Generate_drop_emits_DROP_INDEX_CONCURRENTLY()
    {
        var ops = FerretSql.Render(new DropSearchableIndexOperation { IndexName = "ix_widgets_name_gist_trgm" }, "public");
        var output = string.Concat(ops.Select(s => s.Sql));
        output.Should().Contain("DROP INDEX CONCURRENTLY IF EXISTS");
        output.Should().Be("DROP INDEX CONCURRENTLY IF EXISTS \"ix_widgets_name_gist_trgm\";");
        ops.Should().OnlyContain(s => s.SuppressTransaction);
    }

    [Fact]
    public void Generate_drop_qualifies_index_with_its_schema()
    {
        var ops = FerretSql.Render(
            new DropSearchableIndexOperation { IndexName = "ix_w_name_gist_trgm", Schema = "traffic" }, "public");
        ops.Should().ContainSingle().Which.Sql
            .Should().Be("DROP INDEX CONCURRENTLY IF EXISTS \"traffic\".\"ix_w_name_gist_trgm\";");
    }

    [Fact]
    public void Generate_extension_emits_CREATE_EXTENSION()
    {
        var ops = FerretSql.Render(new EnsurePgTrgmExtensionOperation(), "public");
        var output = string.Concat(ops.Select(s => s.Sql));
        output.Should().Contain("CREATE EXTENSION IF NOT EXISTS \"pg_trgm\"");
        ops.Should().ContainSingle().Which.SuppressTransaction.Should().BeFalse();
    }
}
