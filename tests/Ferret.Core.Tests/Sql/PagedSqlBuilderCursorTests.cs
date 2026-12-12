using Ferret.Abstractions;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Sql;

public class PagedSqlBuilderCursorTests
{
    [Flags] public enum Perms { Read = 1, Write = 2 }

    [SearchableEntity]
    private sealed class Widget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable, Sortable]
        public string Name { get; init; } = "";
        [Sortable] public int Rank { get; init; }
        [Sortable] public Perms Perm { get; init; }
        [Sortable] public string? Nick { get; init; }
    }

    private static EntityMetadata Build()
    {
        var reg = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        return EntityMetadata.From(reg.Get<Widget>(), new PostgresDialect());
    }

    private static readonly List<SortClause> NickThenId =
    [
        new() { Field = "Nick", Direction = SortDirection.Ascending },
        new() { Field = "Id", Direction = SortDirection.Ascending },
    ];

    private static CursorPayload Anchor(string? nick) => new()
    {
        SortKeys = [nick],
        PrimaryKeys = [Guid.NewGuid().ToString("N")],
        Fingerprint = "fp",
    };

    // A string column may hold NULLs, which sort after every value (Postgres ASC default): a
    // forward step past a value also admits the NULL rows.
    [Fact]
    public void Forward_cursor_predicate_over_nullable_column_admits_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NickThenId, Anchor("Brass Hammer"), CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"nick\" > @p0) OR (\"nick\" IS NULL) OR (\"nick\" = @p0 AND \"id\" > @p1))");
        fragment.Parameters.Should().HaveCount(2);
        fragment.Parameters[^1].Should().BeOfType<Guid>();
    }

    [Fact]
    public void Backward_cursor_predicate_over_nullable_column_excludes_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NickThenId, Anchor("Brass Hammer"), CursorDirection.Backward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"nick\" < @p0) OR (\"nick\" = @p0 AND \"id\" < @p1))");
        fragment.Parameters[^1].Should().BeOfType<Guid>();
    }

    [Fact]
    public void Forward_from_null_anchor_only_walks_the_remaining_nulls()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NickThenId, Anchor(null), CursorDirection.Forward, parameterIndex: 3);

        fragment.Sql.Should().Be("((\"nick\" IS NULL AND \"id\" > @p3))");
        fragment.Parameters.Should().ContainSingle().Which.Should().BeOfType<Guid>();
    }

    [Fact]
    public void Backward_from_null_anchor_admits_every_non_null_row()
    {
        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            Build(), NickThenId, Anchor(null), CursorDirection.Backward, parameterIndex: 0);

        fragment.Sql.Should().Be("((\"nick\" IS NOT NULL) OR (\"nick\" IS NULL AND \"id\" < @p0))");
        fragment.Parameters.Should().ContainSingle().Which.Should().BeOfType<Guid>();
    }

    [Fact]
    public void Descending_from_null_anchor_mirrors_ascending()
    {
        List<SortClause> desc =
        [
            new() { Field = "Nick", Direction = SortDirection.Descending },
            new() { Field = "Id", Direction = SortDirection.Descending },
        ];

        // DESC puts NULLs first: forward from a NULL leaves the later NULLs and every value.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor(null), CursorDirection.Forward, 0)
            .Sql.Should().Be("((\"nick\" IS NOT NULL) OR (\"nick\" IS NULL AND \"id\" < @p0))");
        // Forward from a value: smaller values only, never a NULL.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor("m"), CursorDirection.Forward, 0)
            .Sql.Should().Be("((\"nick\" < @p0) OR (\"nick\" = @p0 AND \"id\" < @p1))");
        // Backward from a value: larger values and every NULL.
        PagedSqlBuilder.BuildCursorPredicate(Build(), desc, Anchor("m"), CursorDirection.Backward, 0)
            .Sql.Should().Be("((\"nick\" > @p0) OR (\"nick\" IS NULL) OR (\"nick\" = @p0 AND \"id\" > @p1))");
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
        Action back = () => PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Backward, parameterIndex: 0);

        // The fault names the wire parameter that carried the cursor.
        var ex = act.Should().Throw<Ferret.Abstractions.Models.FerretQueryException>().Which;
        ex.Kind.Should().Be(FerretFaultKind.InvalidCursor);
        ex.Parameter.Should().Be("after");
        ex.Field.Should().Be("after");
        back.Should().Throw<Ferret.Abstractions.Models.FerretQueryException>().Which.Parameter.Should().Be("before");
    }

    [SearchableEntity]
    private sealed class Scored : ISearchableEntity<int>
    {
        public int Id { get; init; }
        [Sortable] public int? Score { get; init; }
    }

    private static (EntityMetadata Meta, IReadOnlyList<SortClause> Sort) BuildScored(SortDirection dir)
    {
        var reg = EntityRegistry.Build([typeof(Scored)], new SnakeCaseNamingStrategy());
        var meta = EntityMetadata.From(reg.Get<Scored>(), new PostgresDialect());
        return (meta, PagedSqlBuilder.EnsureTiebreaker(meta, [new SortClause { Field = "Score", Direction = dir }]));
    }

    [Fact]
    public void Null_anchor_forward_asc_seeks_within_nulls()
    {
        var (meta, sort) = BuildScored(SortDirection.Ascending);
        var cursor = new CursorPayload { SortKeys = [null], PrimaryKeys = ["5"], Fingerprint = "fp" };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0);

        fragment.Sql.Should().Contain("\"score\" IS NULL AND \"id\" > @p0");
        fragment.Sql.Should().NotContain("\"score\" >");
        fragment.Parameters.Should().Equal(5);
    }

    [Fact]
    public void Null_anchor_at_nonzero_parameter_index_uses_that_index()
    {
        var (meta, sort) = BuildScored(SortDirection.Ascending);
        var cursor = new CursorPayload { SortKeys = [null], PrimaryKeys = ["5"], Fingerprint = "fp" };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, parameterIndex: 3);

        fragment.Sql.Should().Contain("\"score\" IS NULL AND \"id\" > @p3");
        fragment.Sql.Should().NotContain("@p0").And.NotContain("@p4");
        fragment.Parameters.Should().Equal([5]); // the null anchor binds nothing, only the key
    }

    [Fact]
    public void Value_anchor_forward_asc_includes_nulls()
    {
        var (meta, sort) = BuildScored(SortDirection.Ascending);
        var cursor = new CursorPayload { SortKeys = ["3"], PrimaryKeys = ["5"], Fingerprint = "fp" };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0);

        fragment.Sql.Should().Contain("(\"score\" > @p0) OR (\"score\" IS NULL)");
        fragment.Sql.Should().Contain("\"score\" = @p0 AND \"id\" > @p1");
        fragment.Parameters.Should().Equal(3, 5);
    }

    [Fact]
    public void Null_anchor_forward_desc_moves_to_values()
    {
        var (meta, sort) = BuildScored(SortDirection.Descending);
        var cursor = new CursorPayload { SortKeys = [null], PrimaryKeys = ["5"], Fingerprint = "fp" };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0);

        fragment.Sql.Should().Contain("\"score\" IS NOT NULL");
        fragment.Sql.Should().Contain("\"score\" IS NULL AND \"id\" < @p0");
        fragment.Parameters.Should().Equal(5);
    }

    private static string ForwardSql<T>(string field, string key) where T : class, ISearchableEntity<Guid>
    {
        var meta = EntityMetadata.From(EntityRegistry.Build([typeof(T)], new SnakeCaseNamingStrategy()).Get<T>(), new PostgresDialect());
        var sort = PagedSqlBuilder.EnsureTiebreaker(meta, [new SortClause { Field = field, Direction = SortDirection.Ascending }]);
        var cursor = new CursorPayload { SortKeys = [key], PrimaryKeys = [Guid.NewGuid().ToString("N")], Fingerprint = "fp" };
        return PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0).Sql;
    }

    [Fact]
    public void Null_anchor_on_a_non_null_declared_string_takes_the_null_aware_form_not_a_400()
    {
        var meta = Build();
        var sort = PagedSqlBuilder.EnsureTiebreaker(meta, [new SortClause { Field = "Name", Direction = SortDirection.Descending }]);
        var cursor = new CursorPayload { SortKeys = [null], PrimaryKeys = [Guid.NewGuid().ToString("N")], Fingerprint = "fp" };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0);

        fragment.Sql.Should().Contain("\"name\" IS NOT NULL");
    }

    [Fact]
    public void Null_anchor_on_a_non_nullable_value_type_is_rejected()
    {
        var meta = Build();
        var sort = PagedSqlBuilder.EnsureTiebreaker(meta, [new SortClause { Field = "Rank", Direction = SortDirection.Ascending }]);
        var cursor = new CursorPayload { SortKeys = [null], PrimaryKeys = [Guid.NewGuid().ToString("N")], Fingerprint = "fp" };

        var act = () => PagedSqlBuilder.BuildCursorPredicate(meta, sort, cursor, CursorDirection.Forward, 0);

        act.Should().Throw<InvalidCursorException>();
    }

    [Fact]
    public void Non_nullable_string_sort_takes_the_row_value_form() =>
        ForwardSql<Widget>("Name", "Brass Hammer").Should().Be("(\"name\", \"id\") > (@p0, @p1)");

    [Fact]
    public void Nullable_string_sort_takes_the_null_aware_form() =>
        ForwardSql<Widget>("Nick", "Brass Hammer")
            .Should().Be("((\"nick\" > @p0) OR (\"nick\" IS NULL) OR (\"nick\" = @p0 AND \"id\" > @p1))");

    [Fact]
    public void Oblivious_string_sort_takes_the_null_aware_form() =>
        ForwardSql<Oblivious>("Name", "Brass Hammer")
            .Should().Be("((\"name\" > @p0) OR (\"name\" IS NULL) OR (\"name\" = @p0 AND \"id\" > @p1))");

    // FormatAnchor writes an enum with ToString(): "Read, Write" for a flags combo, "8" for an undefined value.
    // Anchors are server-written, so they decode leniently even though caller filters are names-only.
    [Theory]
    [InlineData("Read, Write", Perms.Read | Perms.Write)]
    [InlineData("8", (Perms)8)]
    public void Cursor_anchor_decodes_flags_combo_and_undefined_enum_values(string anchor, Perms expected)
    {
        var payload = new CursorPayload { SortKeys = [anchor], PrimaryKeys = [Guid.NewGuid().ToString("N")], Fingerprint = "fp" };
        var sort = new List<SortClause>
        {
            new() { Field = "Perm", Direction = SortDirection.Ascending },
            new() { Field = "Id", Direction = SortDirection.Ascending },
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(Build(), sort, payload, CursorDirection.Forward, 0);

        fragment.Parameters[0].Should().Be(expected);
    }
}

#nullable disable
[SearchableEntity]
internal sealed class Oblivious : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Sortable] public string Name { get; init; }
}
