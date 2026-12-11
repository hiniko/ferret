using Ferret.Abstractions;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Sql;

public class PagedSqlBuilderCursorTests
{
    [SearchableEntity]
    private sealed class Widget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable, Sortable]
        public string Name { get; init; } = "";
    }

    private static EntityMetadata Build()
    {
        var reg = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        return EntityMetadata.From(reg.Get<Widget>(), new PostgresDialect());
    }

    private static readonly List<SortClause> NameThenId =
    [
        new() { Field = "Name", Direction = SortDirection.Ascending },
        new() { Field = "Id", Direction = SortDirection.Ascending },
    ];

    private static CursorPayload Anchor(string? name) => new()
    {
        SortKeys = [name],
        PrimaryKeys = [Guid.NewGuid().ToString("N")],
        Fingerprint = "fp",
    };

    // A string column may hold NULLs, which sort after every value (Postgres ASC default): a
    // forward step past a value also admits the NULL rows.
    [Fact]
    public void Forward_cursor_predicate_over_nullable_column_admits_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NameThenId, Anchor("Brass Hammer"), CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"name\" > @p0) OR (\"name\" IS NULL) OR (\"name\" = @p0 AND \"id\" > @p1))");
        fragment.Parameters.Should().HaveCount(2);
        fragment.Parameters[^1].Should().BeOfType<Guid>();
    }

    [Fact]
    public void Backward_cursor_predicate_over_nullable_column_excludes_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NameThenId, Anchor("Brass Hammer"), CursorDirection.Backward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"name\" < @p0) OR (\"name\" = @p0 AND \"id\" < @p1))");
        fragment.Parameters[^1].Should().BeOfType<Guid>();
    }

    [Fact]
    public void Forward_from_null_anchor_only_walks_the_remaining_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NameThenId, Anchor(null), CursorDirection.Forward, parameterIndex: 3);

        fragment.Sql.Should().Be("((\"name\" IS NULL AND \"id\" > @p3))");
        fragment.Parameters.Should().ContainSingle().Which.Should().BeOfType<Guid>();
    }

    [Fact]
    public void Backward_from_null_anchor_admits_every_non_null_row()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NameThenId, Anchor(null), CursorDirection.Backward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"name\" IS NOT NULL) OR (\"name\" IS NULL AND \"id\" < @p0))");
        fragment.Parameters.Should().ContainSingle().Which.Should().BeOfType<Guid>();
    }

    [Fact]
    public void Descending_from_null_anchor_mirrors_ascending()
    {
        List<SortClause> desc =
        [
            new() { Field = "Name", Direction = SortDirection.Descending },
            new() { Field = "Id", Direction = SortDirection.Descending },
        ];

        // DESC puts NULLs first: forward from a NULL leaves the later NULLs and every value.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor(null), CursorDirection.Forward, 0)
            .Sql.Should().Be("((\"name\" IS NOT NULL) OR (\"name\" IS NULL AND \"id\" < @p0))");
        // Forward from a value: smaller values only, never a NULL.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor("m"), CursorDirection.Forward, 0)
            .Sql.Should().Be("((\"name\" < @p0) OR (\"name\" = @p0 AND \"id\" < @p1))");
        // Backward from a value: larger values and every NULL.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor("m"), CursorDirection.Backward, 0)
            .Sql.Should().Be("((\"name\" > @p0) OR (\"name\" IS NULL) OR (\"name\" = @p0 AND \"id\" > @p1))");
    }

    [Fact]
    public void Non_nullable_value_type_columns_keep_the_row_value_fast_path()
    {
        var meta = BuildComposite(3);
        List<SortClause> sort =
        [
            new() { Field = "Region", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Sku", Direction = SortDirection.Ascending },
        ];
        var cursor = new CursorPayload
        {
            SortKeys = ["7"], PrimaryKeys = [Guid.NewGuid().ToString("N"), "7", "ABC"], Fingerprint = "fp",
        };

        // "region" is an int and every other column is a key part: none can be NULL.
        PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0)
            .Sql.Should().Be("(\"region\", \"tenant_id\", \"sku\") > (@p0, @p1, @p2)");
    }

    [Fact]
    public void Tiebreaker_pk_appended_when_user_sort_lacks_pk()
    {
        var meta = Build();
        var sort = new List<SortClause>
        {
            new() { Field = "Name", Direction = SortDirection.Ascending },
        };

        var result = PagedSqlBuilder.EnsureTiebreaker(meta, sort);

        result.Should().HaveCount(2);
        result[^1].Field.Should().Be("Id");
        result[^1].Direction.Should().Be(SortDirection.Ascending);
    }

    [Fact]
    public void Tiebreaker_pk_not_duplicated_when_already_present()
    {
        var meta = Build();
        var sort = new List<SortClause>
        {
            new() { Field = "Name", Direction = SortDirection.Ascending },
            new() { Field = "Id", Direction = SortDirection.Descending },
        };

        var result = PagedSqlBuilder.EnsureTiebreaker(meta, sort);

        result.Should().HaveCount(2);
        result[^1].Field.Should().Be("Id");
        result[^1].Direction.Should().Be(SortDirection.Descending);
    }

    private static EntityMetadata BuildComposite(int keyParts)
    {
        var parts = new[]
        {
            new KeyPart { PropertyName = "TenantId", ColumnName = "tenant_id", ClrType = typeof(Guid) },
            new KeyPart { PropertyName = "Region", ColumnName = "region", ClrType = typeof(int) },
            new KeyPart { PropertyName = "Sku", ColumnName = "sku", ClrType = typeof(string) },
        };
        var key = parts.Take(keyParts).ToArray();
        return new EntityMetadata
        {
            TableName = "items",
            Key = key,
            QuotedTable = "\"items\"",
            ColumnByPropertyName = new Dictionary<string, string>
            {
                ["TenantId"] = "tenant_id",
                ["Region"] = "region",
                ["Sku"] = "sku",
                ["Name"] = "name",
            },
            ClrTypeByPropertyName = new Dictionary<string, Type>
            {
                ["TenantId"] = typeof(Guid),
                ["Region"] = typeof(int),
                ["Sku"] = typeof(string),
                ["Name"] = typeof(string),
            },
            Filterable = new Dictionary<string, FilterableAttribute>(),
            Sortable = new HashSet<string> { "TenantId", "Region", "Sku", "Name" },
            Dialect = new PostgresDialect(),
        };
    }

    [Fact]
    public void CursorPredicate_two_part_key_uses_both_pks()
    {
        var meta = BuildComposite(2);
        var sort = new List<SortClause>
        {
            new() { Field = "Name", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Region", Direction = SortDirection.Ascending },
        };
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [tenant.ToString("N"), "42"],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        // "name" may hold NULLs: expanded; the non-null key suffix keeps the row-value comparison.
        fragment.Sql.Should().Be(
            "((\"name\" > @p0) OR (\"name\" IS NULL) OR (\"name\" = @p0 AND (\"tenant_id\", \"region\") > (@p1, @p2)))");
        fragment.Parameters.Should().HaveCount(3);
        fragment.Parameters[0].Should().Be("Brass Hammer");
        fragment.Parameters[1].Should().Be(tenant);
        fragment.Parameters[2].Should().Be(42);
    }

    [Fact]
    public void CursorPredicate_three_part_key()
    {
        var meta = BuildComposite(3);
        var sort = new List<SortClause>
        {
            new() { Field = "Name", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Region", Direction = SortDirection.Ascending },
            new() { Field = "Sku", Direction = SortDirection.Ascending },
        };
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [tenant.ToString("N"), "7", "ABC-123"],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Contain("(\"name\" = @p0 AND (\"tenant_id\", \"region\", \"sku\") > (@p1, @p2, @p3))");
        fragment.Parameters.Should().HaveCount(4);
        fragment.Parameters[1].Should().Be(tenant);
        fragment.Parameters[2].Should().Be(7);
        fragment.Parameters[3].Should().Be("ABC-123");
    }

    [Fact]
    public void CursorPredicate_descending_forward_uses_less_than_and_mixed_expands()
    {
        var meta = BuildComposite(2);
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload { SortKeys = ["x"], PrimaryKeys = [tenant.ToString("N"), "1"], Fingerprint = "fp" };
        SortClause S(string f, SortDirection d) => new() { Field = f, Direction = d };

        var desc = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Name", SortDirection.Descending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Forward, 0);
        desc.Sql.Should().Contain(") < (");

        var mixed = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Name", SortDirection.Ascending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Forward, 0);
        mixed.Sql.Should().Be(
            "((\"name\" > @p0) OR (\"name\" IS NULL) OR (\"name\" = @p0 AND (\"tenant_id\", \"region\") < (@p1, @p2)))");

        var back = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Name", SortDirection.Descending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Backward, 0);
        back.Sql.Should().Contain(") > (");

        var backMixed = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Name", SortDirection.Ascending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Backward, 0);
        backMixed.Sql.Should().Be(
            "((\"name\" < @p0) OR (\"name\" = @p0 AND (\"tenant_id\", \"region\") > (@p1, @p2)))");

        var asc = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Name", SortDirection.Ascending), S("TenantId", SortDirection.Ascending), S("Region", SortDirection.Ascending)],
            cursor, CursorDirection.Backward, 0);
        asc.Sql.Should().Contain(") < (");

        // Mixed directions over non-null columns: one OR term per direction change.
        var keysMixed = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Region", SortDirection.Ascending), S("TenantId", SortDirection.Descending)],
            new CursorPayload { SortKeys = ["1"], PrimaryKeys = [tenant.ToString("N"), "1"], Fingerprint = "fp" },
            CursorDirection.Forward, 0);
        keysMixed.Sql.Should().Be("((\"region\" > @p0) OR (\"region\" = @p0 AND \"tenant_id\" < @p1))");
    }

    [Fact]
    public void CursorPredicate_count_mismatch_throws()
    {
        var meta = BuildComposite(2);
        var sort = new List<SortClause>
        {
            new() { Field = "Name", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Region", Direction = SortDirection.Ascending },
        };
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [Guid.NewGuid().ToString("N")],
            Fingerprint = "fp",
        };

        Action act = () => PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        act.Should().Throw<Ferret.Abstractions.Models.FerretQueryException>().Which.Field.Should().Be("cursor");
    }
}
