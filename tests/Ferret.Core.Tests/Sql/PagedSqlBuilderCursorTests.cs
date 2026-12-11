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
        [Sortable] public int Rank { get; init; }
        [Sortable] public string? Nick { get; init; }
    }

    private static EntityMetadata Build()
    {
        var reg = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        return EntityMetadata.From(reg.Get<Widget>(), new PostgresDialect());
    }

    [Fact]
    public void Forward_cursor_predicate_compiles_to_tuple_gt()
    {
        var meta = Build();
        var sort = new List<SortClause>
        {
            new() { Field = "Rank", Direction = SortDirection.Ascending },
            new() { Field = "Id", Direction = SortDirection.Ascending },
        };
        var cursor = new CursorPayload
        {
            SortKeys = ["7"],
            PrimaryKeys = [Guid.NewGuid().ToString("N")],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Contain("(\"rank\", \"id\") > (");
        fragment.Sql.Should().NotContain("<");
        fragment.Parameters[^1].Should().BeOfType<Guid>();
    }

    [Fact]
    public void Backward_cursor_predicate_compiles_to_tuple_lt()
    {
        var meta = Build();
        var sort = new List<SortClause>
        {
            new() { Field = "Rank", Direction = SortDirection.Ascending },
            new() { Field = "Id", Direction = SortDirection.Ascending },
        };
        var cursor = new CursorPayload
        {
            SortKeys = ["7"],
            PrimaryKeys = [Guid.NewGuid().ToString("N")],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Backward, parameterIndex: 0);

        fragment.Sql.Should().Contain("(\"rank\", \"id\") < (");
        fragment.Parameters[^1].Should().BeOfType<Guid>();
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
                ["Rank"] = "rank",
            },
            ClrTypeByPropertyName = new Dictionary<string, Type>
            {
                ["TenantId"] = typeof(Guid),
                ["Region"] = typeof(int),
                ["Sku"] = typeof(string),
                ["Name"] = typeof(string),
                ["Rank"] = typeof(int),
            },
            Filterable = new Dictionary<string, FilterableAttribute>(),
            Sortable = new HashSet<string> { "TenantId", "Region", "Sku", "Name", "Rank" },
            Dialect = new PostgresDialect(),
        };
    }

    [Fact]
    public void CursorPredicate_two_part_key_uses_both_pks()
    {
        var meta = BuildComposite(2);
        var sort = new List<SortClause>
        {
            new() { Field = "Rank", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Region", Direction = SortDirection.Ascending },
        };
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["50"],
            PrimaryKeys = [tenant.ToString("N"), "42"],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Contain("(\"rank\", \"tenant_id\", \"region\") > (");
        fragment.Parameters.Should().HaveCount(3);
        fragment.Parameters[0].Should().Be(50);
        fragment.Parameters[1].Should().Be(tenant);
        fragment.Parameters[2].Should().Be(42);
    }

    [Fact]
    public void CursorPredicate_three_part_key()
    {
        var meta = BuildComposite(3);
        var sort = new List<SortClause>
        {
            new() { Field = "Rank", Direction = SortDirection.Ascending },
            new() { Field = "TenantId", Direction = SortDirection.Ascending },
            new() { Field = "Region", Direction = SortDirection.Ascending },
            new() { Field = "Sku", Direction = SortDirection.Ascending },
        };
        var tenant = Guid.NewGuid();
        var cursor = new CursorPayload
        {
            SortKeys = ["50"],
            PrimaryKeys = [tenant.ToString("N"), "7", "ABC-123"],
            Fingerprint = "fp",
        };

        var fragment = PagedSqlBuilder.BuildCursorPredicate(
            meta, sort, cursor, CursorDirection.Forward, parameterIndex: 0);

        fragment.Sql.Should().Contain("(\"rank\", \"tenant_id\", \"region\", \"sku\") > (");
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
        var cursor = new CursorPayload { SortKeys = ["50"], PrimaryKeys = [tenant.ToString("N"), "1"], Fingerprint = "fp" };
        SortClause S(string f, SortDirection d) => new() { Field = f, Direction = d };

        var desc = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Rank", SortDirection.Descending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Forward, 0);
        desc.Sql.Should().Contain(") < (");

        var mixed = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Rank", SortDirection.Ascending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Forward, 0);
        mixed.Sql.Should().Contain("(\"rank\" = @p0 AND \"tenant_id\" = @p1 AND \"region\" < @p2)");

        var back = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Rank", SortDirection.Descending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Backward, 0);
        back.Sql.Should().Contain(") > (");

        var backMixed = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Rank", SortDirection.Ascending), S("TenantId", SortDirection.Descending), S("Region", SortDirection.Descending)],
            cursor, CursorDirection.Backward, 0);
        backMixed.Sql.Should().Contain("(\"rank\" < @p0) OR (\"rank\" = @p0 AND \"tenant_id\" > @p1) OR (\"rank\" = @p0 AND \"tenant_id\" = @p1 AND \"region\" > @p2)");

        var asc = PagedSqlBuilder.BuildCursorPredicate(meta,
            [S("Rank", SortDirection.Ascending), S("TenantId", SortDirection.Ascending), S("Region", SortDirection.Ascending)],
            cursor, CursorDirection.Backward, 0);
        asc.Sql.Should().Contain(") < (");
        mixed.Sql.Should().Contain("(\"rank\" > @p0) OR (\"rank\" = @p0 AND \"tenant_id\" < @p1)");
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

        fragment.Sql.Should().Contain("(\"score\" > @p0 OR \"score\" IS NULL)");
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
            .Should().Be("((\"nick\" > @p0 OR \"nick\" IS NULL) OR (\"nick\" = @p0 AND \"id\" > @p1))");

    [Fact]
    public void Oblivious_string_sort_takes_the_null_aware_form() =>
        ForwardSql<Oblivious>("Name", "Brass Hammer")
            .Should().Be("((\"name\" > @p0 OR \"name\" IS NULL) OR (\"name\" = @p0 AND \"id\" > @p1))");
}

#nullable disable
[SearchableEntity]
internal sealed class Oblivious : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Sortable] public string Name { get; init; }
}
