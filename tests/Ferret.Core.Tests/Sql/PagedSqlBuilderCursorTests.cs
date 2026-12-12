using System.Text.RegularExpressions;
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
        [Sortable(Nulls = Nulls.Last)] public string? Nick { get; init; }
        [Sortable(Nulls = Nulls.First)] public int? Due { get; init; }
    }

    private static EntityMetadata Build()
    {
        var reg = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        return EntityMetadata.From(reg.Get<Widget>(), new PostgresDialect());
    }

    private static readonly EntityMetadata Meta = Build();
    private static readonly string T = Meta.QuotedTable;
    private static readonly Guid G = Guid.NewGuid();
    private const int Fetch = 6;
    private const string L = "LIMIT 6 OFFSET 0";

    private static SortClause Asc(string f) => new() { Field = f, Direction = SortDirection.Ascending };
    private static SortClause Desc(string f) => new() { Field = f, Direction = SortDirection.Descending };

    private static CursorPayload Anchor(params string?[] sortKeys) => new()
    {
        SortKeys = sortKeys,
        PrimaryKeys = [G.ToString("N")],
        Fingerprint = "fp",
    };

    private static SqlFragment Page(
        IReadOnlyList<SortClause> sort, CursorPayload? anchor,
        CursorDirection direction = CursorDirection.Forward, SqlFragment? filter = null) =>
        PagedSqlBuilder.BuildCursorPage(Meta, filter, PagedSqlBuilder.EnsureTiebreaker(Meta, sort), anchor, direction, Fetch);

    [Fact]
    public void Non_null_sort_keeps_the_row_value_keyset()
    {
        var page = Page([Asc("Rank")], Anchor("5"));

        page.Sql.Should().Be($"SELECT \"id\" FROM {T} WHERE (\"rank\", \"id\") > (@p0, @p1) ORDER BY \"rank\" ASC, \"id\" ASC {L}");
        page.Parameters.Should().Equal(5, G);
    }

    [Fact]
    public void Non_null_first_page_has_no_where()
    {
        var page = Page([Asc("Rank")], null);

        page.Sql.Should().Be($"SELECT \"id\" FROM {T} ORDER BY \"rank\" ASC, \"id\" ASC {L}");
        page.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Nulls_last_forward_from_a_value_reads_both_ranges()
    {
        var page = Page([Asc("Nick")], Anchor("b"));

        page.Sql.Should().Be(
            $"SELECT \"id\" FROM ((SELECT \"id\", \"nick\" FROM {T} WHERE \"nick\" IS NOT NULL AND (\"nick\", \"id\") > (@p0, @p1) ORDER BY \"nick\" ASC, \"id\" ASC {L}) UNION ALL (SELECT \"id\", \"nick\" FROM {T} WHERE \"nick\" IS NULL ORDER BY \"nick\" ASC, \"id\" ASC {L})) p ORDER BY \"nick\" IS NULL, \"nick\" ASC, \"id\" ASC {L}");
        page.Parameters.Should().Equal("b", G);
    }

    [Fact]
    public void Nulls_last_forward_from_a_null_reads_one_range()
    {
        var page = Page([Asc("Nick")], Anchor([null]));

        page.Sql.Should().Be($"SELECT \"id\" FROM {T} WHERE \"nick\" IS NULL AND \"id\" > @p0 ORDER BY \"nick\" ASC, \"id\" ASC {L}");
        page.Parameters.Should().Equal(G);
    }

    [Fact]
    public void Nulls_last_backward_from_a_value_reads_one_range()
    {
        var page = Page([Asc("Nick")], Anchor("b"), CursorDirection.Backward);

        page.Sql.Should().NotContain("UNION");
        page.Sql.Should().Contain("\"nick\" IS NOT NULL AND (\"nick\", \"id\") < (@p0, @p1)");
        page.Sql.Should().Contain("ORDER BY \"nick\" DESC, \"id\" DESC");
    }

    [Fact]
    public void Nulls_last_backward_from_a_null_reads_nulls_then_values()
    {
        var page = Page([Asc("Nick")], Anchor([null]), CursorDirection.Backward);

        page.Sql.Should().Contain("\"nick\" IS NULL AND \"id\" < @p0");
        page.Sql.Should().Contain("WHERE \"nick\" IS NOT NULL ORDER BY");
        page.Sql.Should().Contain(") p ORDER BY \"nick\" IS NOT NULL, \"nick\" DESC, \"id\" DESC");
        page.Parameters.Should().Equal(G);
    }

    [Fact]
    public void Descending_keeps_nulls_last()
    {
        var page = Page([Desc("Nick")], Anchor("b"));

        page.Sql.Should().Contain("(\"nick\", \"id\") < (@p0, @p1)");
        page.Sql.Should().Contain("WHERE \"nick\" IS NULL ORDER BY \"nick\" DESC");
        page.Sql.Should().Contain(") p ORDER BY \"nick\" IS NULL, \"nick\" DESC, \"id\" DESC");
    }

    [Fact]
    public void Nulls_first_forward_from_a_value_reads_one_range()
    {
        var page = Page([Asc("Due")], Anchor("3"));

        page.Sql.Should().NotContain("UNION");
        page.Sql.Should().Contain("\"due\" IS NOT NULL AND (\"due\", \"id\") > (@p0, @p1)");
        page.Parameters.Should().Equal(3, G);
    }

    [Fact]
    public void Nulls_first_forward_from_a_null_crosses_into_values()
    {
        var page = Page([Asc("Due")], Anchor([null]));

        page.Sql.Should().Contain("UNION ALL");
        page.Sql.Should().Contain("\"due\" IS NULL AND \"id\" > @p0");
        page.Sql.Should().Contain("WHERE \"due\" IS NOT NULL ORDER BY");
        page.Sql.Should().Contain(") p ORDER BY \"due\" IS NOT NULL, \"due\" ASC, \"id\" ASC");
    }

    [Fact]
    public void Nulls_first_backward_from_a_value_reads_values_then_nulls()
    {
        // Backward on NULLS FIRST: the walk meets values first (descending), then every NULL.
        var page = Page([Asc("Due")], Anchor("3"), CursorDirection.Backward);

        page.Sql.Should().Contain("\"due\" IS NOT NULL AND (\"due\", \"id\") < (@p0, @p1)");
        page.Sql.Should().Contain("WHERE \"due\" IS NULL ORDER BY \"due\" DESC, \"id\" DESC");
        page.Sql.Should().Contain(") p ORDER BY \"due\" IS NULL, \"due\" DESC, \"id\" DESC");
    }

    [Fact]
    public void Nulls_first_backward_from_a_null_reads_one_range()
    {
        // Backward on NULLS FIRST from a NULL: only the NULLs before it remain; no value precedes a NULL.
        var page = Page([Asc("Due")], Anchor([null]), CursorDirection.Backward);

        page.Sql.Should().Be($"SELECT \"id\" FROM {T} WHERE \"due\" IS NULL AND \"id\" < @p0 ORDER BY \"due\" DESC, \"id\" DESC {L}");
        page.Parameters.Should().Equal(G);
    }

    [Fact]
    public void Two_nullable_columns_are_refused_before_any_sql()
    {
        var act = () => Page([Asc("Nick"), Asc("Due")], null);

        act.Should().Throw<InvalidOperationException>().WithMessage("*at most one nullable column*");
    }

    [Fact]
    public void First_page_reads_both_ranges()
    {
        var page = Page([Asc("Nick")], null);

        page.Sql.Should().Contain("WHERE \"nick\" IS NOT NULL ORDER BY");
        page.Sql.Should().Contain("WHERE \"nick\" IS NULL ORDER BY");
        page.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Non_leading_nullable_column()
    {
        var fromValue = Page([Asc("Rank"), Asc("Nick")], Anchor("5", "b"));

        fromValue.Sql.Should().Contain("SELECT \"id\", \"rank\", \"nick\" FROM");
        fromValue.Sql.Should().Contain("\"nick\" IS NOT NULL AND (\"rank\", \"nick\", \"id\") > (@p0, @p1, @p2)");
        fromValue.Sql.Should().Contain("\"nick\" IS NULL AND \"rank\" >= @p0");
        fromValue.Sql.Should().Contain(") p ORDER BY \"rank\" ASC, \"nick\" IS NULL, \"nick\" ASC, \"id\" ASC");
        fromValue.Parameters.Should().Equal(5, "b", G);

        var fromNull = Page([Asc("Rank"), Asc("Nick")], Anchor("5", null));

        fromNull.Sql.Should().Contain("\"nick\" IS NULL AND (\"rank\", \"id\") > (@p0, @p1)");
        fromNull.Sql.Should().Contain("\"nick\" IS NOT NULL AND \"rank\" > @p0");
        fromNull.Parameters.Should().Equal(5, G);
    }

    [Fact]
    public void Mixed_directions_expand_lexicographically()
    {
        var page = Page([Asc("Nick"), Desc("Rank")], Anchor("b", "5"));

        page.Sql.Should().Contain(
            "\"nick\" IS NOT NULL AND ((\"nick\" > @p0) OR (\"nick\" = @p0 AND (\"rank\", \"id\") < (@p1, @p2)))");
        page.Sql.Should().Contain("WHERE \"nick\" IS NULL ORDER BY");
    }

    [Fact]
    public void Mixed_directions_inclusive_prefix_keeps_the_final_comparison_inclusive()
    {
        // Z after a value anchor on NULLS LAST: every NULL whose prefix is at or after the anchor's.
        var page = Page([Asc("Rank"), Desc("Name"), Asc("Nick")], Anchor("5", "n", "b"));

        page.Sql.Should().Contain("\"nick\" IS NULL AND ((\"rank\" > @p0) OR (\"rank\" = @p0 AND \"name\" <= @p1))");
    }

    [Fact]
    public void Filters_repeat_in_both_branches_with_shared_parameters()
    {
        var filter = new SqlFragment("\"name\" = @p0", ["x"]);

        var page = Page([Asc("Nick")], Anchor("b"), filter: filter);

        Regex.Matches(page.Sql, "\"name\" = @p0").Count.Should().Be(2);
        page.Sql.Should().Contain("(\"nick\", \"id\") > (@p1, @p2)");
        page.Parameters.Should().Equal("x", "b", G);
    }

    [Fact]
    public void Filter_on_a_single_range_page_precedes_the_keyset()
    {
        var page = Page([Asc("Rank")], Anchor("5"), filter: new SqlFragment("\"name\" = @p0", ["x"]));

        page.Sql.Should().Contain("WHERE \"name\" = @p0 AND (\"rank\", \"id\") > (@p1, @p2) ORDER BY");
        page.Parameters.Should().Equal("x", 5, G);
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Rank")]
    public void Null_anchor_on_a_non_null_column_is_InvalidCursor(string field)
    {
        var forward = () => Page([Asc(field)], Anchor([null]));
        var backward = () => Page([Asc(field)], Anchor([null]), CursorDirection.Backward);

        var ex = forward.Should().Throw<InvalidCursorException>().Which;
        ex.Kind.Should().Be(FerretFaultKind.InvalidCursor);
        ex.Parameter.Should().Be("after");
        backward.Should().Throw<InvalidCursorException>().Which.Parameter.Should().Be("before");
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

    private static SqlFragment CompositePage(
        EntityMetadata meta, IReadOnlyList<SortClause> sort, CursorPayload cursor,
        CursorDirection direction = CursorDirection.Forward) =>
        PagedSqlBuilder.BuildCursorPage(meta, null, sort, cursor, direction, Fetch);

    [Fact]
    public void Composite_key_row_value_covers_every_key_part()
    {
        var meta = BuildComposite(3);
        var cursor = new CursorPayload
        {
            SortKeys = ["7"], PrimaryKeys = [Guid.NewGuid().ToString("N"), "7", "ABC"], Fingerprint = "fp",
        };

        // "region" is an int and every other column is a key part: none can be NULL.
        var page = CompositePage(meta, [Asc("Region"), Asc("TenantId"), Asc("Sku")], cursor);

        page.Sql.Should().Be(
            "SELECT \"tenant_id\", \"region\", \"sku\" FROM \"items\" WHERE (\"region\", \"tenant_id\", \"sku\") > (@p0, @p1, @p2) "
            + $"ORDER BY \"region\" ASC, \"tenant_id\" ASC, \"sku\" ASC {L}");
    }

    [Fact]
    public void CursorPage_two_part_key_uses_both_pks()
    {
        var meta = BuildComposite(2);
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [tenant.ToString("N"), "42"],
            Fingerprint = "fp",
        };

        var page = CompositePage(meta, [Asc("Name"), Asc("TenantId"), Asc("Region")], cursor);

        // Hand-built metadata declares no nullable sortable: "name" takes the row-value keyset.
        page.Sql.Should().Contain("(\"name\", \"tenant_id\", \"region\") > (@p0, @p1, @p2)");
        page.Parameters.Should().Equal("Brass Hammer", tenant, 42);
    }

    [Fact]
    public void CursorPage_three_part_key()
    {
        var meta = BuildComposite(3);
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [tenant.ToString("N"), "7", "ABC-123"],
            Fingerprint = "fp",
        };

        var page = CompositePage(meta, [Asc("Name"), Asc("TenantId"), Asc("Region"), Asc("Sku")], cursor);

        page.Sql.Should().Contain("(\"name\", \"tenant_id\", \"region\", \"sku\") > (@p0, @p1, @p2, @p3)");
        page.Parameters.Should().Equal("Brass Hammer", tenant, 7, "ABC-123");
    }

    [Fact]
    public void CursorPage_descending_forward_uses_less_than_and_mixed_expands()
    {
        var meta = BuildComposite(2);
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload { SortKeys = ["x"], PrimaryKeys = [tenant.ToString("N"), "1"], Fingerprint = "fp" };

        CompositePage(meta, [Desc("Name"), Desc("TenantId"), Desc("Region")], cursor)
            .Sql.Should().Contain(") < (");

        CompositePage(meta, [Asc("Name"), Desc("TenantId"), Desc("Region")], cursor)
            .Sql.Should().Contain("WHERE ((\"name\" > @p0) OR (\"name\" = @p0 AND (\"tenant_id\", \"region\") < (@p1, @p2))) ORDER BY");

        CompositePage(meta, [Desc("Name"), Desc("TenantId"), Desc("Region")], cursor, CursorDirection.Backward)
            .Sql.Should().Contain(") > (");

        CompositePage(meta, [Asc("Name"), Desc("TenantId"), Desc("Region")], cursor, CursorDirection.Backward)
            .Sql.Should().Contain("WHERE ((\"name\" < @p0) OR (\"name\" = @p0 AND (\"tenant_id\", \"region\") > (@p1, @p2))) ORDER BY");

        CompositePage(meta, [Asc("Name"), Asc("TenantId"), Asc("Region")], cursor, CursorDirection.Backward)
            .Sql.Should().Contain(") < (");

        // Mixed directions over non-null columns: one OR term per direction change.
        CompositePage(meta, [Asc("Region"), Desc("TenantId")],
                new CursorPayload { SortKeys = ["1"], PrimaryKeys = [tenant.ToString("N"), "1"], Fingerprint = "fp" })
            .Sql.Should().Contain("WHERE ((\"region\" > @p0) OR (\"region\" = @p0 AND \"tenant_id\" < @p1)) ORDER BY");
    }

    [Fact]
    public void CursorPage_count_mismatch_throws()
    {
        var meta = BuildComposite(2);
        List<SortClause> sort = [Asc("Name"), Asc("TenantId"), Asc("Region")];
        var cursor = new CursorPayload
        {
            SortKeys = ["Brass Hammer"],
            PrimaryKeys = [Guid.NewGuid().ToString("N")],
            Fingerprint = "fp",
        };

        Action act = () => CompositePage(meta, sort, cursor);
        Action back = () => CompositePage(meta, sort, cursor, CursorDirection.Backward);

        // The fault names the wire parameter that carried the cursor.
        var ex = act.Should().Throw<Ferret.Abstractions.Models.FerretQueryException>().Which;
        ex.Kind.Should().Be(FerretFaultKind.InvalidCursor);
        ex.Parameter.Should().Be("after");
        ex.Field.Should().Be("after");
        back.Should().Throw<Ferret.Abstractions.Models.FerretQueryException>().Which.Parameter.Should().Be("before");
    }

    // FormatAnchor writes an enum with ToString(): "Read, Write" for a flags combo, "8" for an undefined value.
    // Anchors are server-written, so they decode leniently even though caller filters are names-only.
    [Theory]
    [InlineData("Read, Write", Perms.Read | Perms.Write)]
    [InlineData("8", (Perms)8)]
    public void Cursor_anchor_decodes_flags_combo_and_undefined_enum_values(string anchor, Perms expected)
    {
        var page = Page([Asc("Perm")], Anchor(anchor));

        page.Sql.Should().Contain("(\"perm\", \"id\") > (@p0, @p1)");
        page.Parameters[0].Should().Be(expected);
    }
}
