using Ferret.Abstractions;
using Ferret.Abstractions.Models;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Sql;

public class PagedSqlBuilderTests
{
    private enum Colour { Red = 1, Green = 2 }
    [Flags] public enum Perms { Read = 1, Write = 2, Exec = 4 }

    [SearchableEntity]
    private sealed class Widget : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Filterable, Sortable]
        public string Name { get; init; } = "";
        public DateTimeOffset? DeletedAt { get; init; }
        [Filterable] public Guid Ref { get; init; }
        [Filterable] public int Count { get; init; }
        [Filterable] public bool Flag { get; init; }
        [Filterable] public Colour Colour { get; init; }
        [Filterable] public Perms Perm { get; init; }
        [Filterable] public DateTimeOffset? Seen { get; init; }
        [Filterable] public DateTime Stamp { get; init; }
        [Filterable(Operators = [FilterOperator.Equals])] public string Tag { get; init; } = "";
    }

    private static EntityMetadata Build()
    {
        var reg = EntityRegistry.Build([typeof(Widget)], new SnakeCaseNamingStrategy());
        return EntityMetadata.From(reg.Get<Widget>(), new PostgresDialect());
    }

    [Fact]
    public void Compile_filter_equals_emits_parameterised_predicate()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.Equals, Value = "alpha" },
            Build(), parameterIndex: 0);

        fragment.Sql.Should().Be("\"name\" = @p0");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be("alpha");
    }

    [Fact]
    public void Compile_filter_contains_uses_ilike()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.Contains, Value = "frag" },
            Build(), parameterIndex: 3);
        fragment.Sql.Should().Be("\"name\" ILIKE '%' || @p3 || '%'");
    }

    [Theory]
    [InlineData(FilterOperator.NotEquals, "\"name\" <> @p0")]
    [InlineData(FilterOperator.GreaterThanOrEqual, "\"name\" >= @p0")]
    [InlineData(FilterOperator.LessThanOrEqual, "\"name\" <= @p0")]
    public void Compile_filter_comparison_operators_emit_expected_sql(FilterOperator op, string expected)
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = op, Value = "x" },
            Build(), parameterIndex: 0);
        fragment.Sql.Should().Be(expected);
        fragment.Parameters.Should().ContainSingle().Which.Should().Be("x");
    }

    [Theory]
    [InlineData(FilterOperator.IsNull, "\"name\" IS NULL")]
    [InlineData(FilterOperator.NotNull, "\"name\" IS NOT NULL")]
    public void Compile_filter_null_operators_emit_parameterless_predicate(FilterOperator op, string expected)
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = op, Value = "" },
            Build(), parameterIndex: 2);
        fragment.Sql.Should().Be(expected);
        fragment.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Compile_filter_contains_escapes_ilike_metacharacters()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.Contains, Value = @"50%_a\b" },
            Build(), parameterIndex: 0);
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(@"50\%\_a\\b");
    }

    [Fact]
    public void Compile_filter_with_alias_and_prefix_qualifies_column_and_renames_parameter()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.Equals, Value = "alpha" },
            Build(), parameterIndex: 0, tableAlias: "e", parameterPrefix: "f");

        fragment.Sql.Should().Be("e.\"name\" = @f0");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be("alpha");
    }

    [Fact]
    public void Compile_filter_with_alias_and_prefix_applies_to_in_operator()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.In, Value = "a,b" },
            Build(), parameterIndex: 1, tableAlias: "e", parameterPrefix: "f");

        fragment.Sql.Should().Be("e.\"name\" = ANY(@f1)");
    }

    [Fact]
    public void Compile_filter_with_alias_applies_to_null_operators()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.IsNull, Value = "" },
            Build(), parameterIndex: 0, tableAlias: "e");

        fragment.Sql.Should().Be("e.\"name\" IS NULL");
    }

    [Fact]
    public void Compile_filter_in_uses_any_with_typed_array()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.In, Value = "alpha,beta,gamma" },
            Build(), parameterIndex: 0);

        fragment.Sql.Should().Be("\"name\" = ANY(@p0)");
        fragment.Parameters.Should().ContainSingle();
        fragment.Parameters[0].Should().BeOfType<string[]>()
            .Which.Should().Equal("alpha", "beta", "gamma");
    }

    [Fact]
    public void Compile_filter_in_trims_and_drops_empty_values()
    {
        var fragment = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.In, Value = " a , ,b " },
            Build(), parameterIndex: 0);
        ((string[])fragment.Parameters[0]!).Should().Equal("a", "b");
    }

    [Fact]
    public void Compile_filter_in_rejects_empty_value()
    {
        Action act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.In, Value = "" },
            Build(), parameterIndex: 0);
        var ex = act.Should().Throw<FerretQueryException>().Which;
        ex.Field.Should().Be("Name");
        ex.Reason.Should().Contain("at least one value");
    }

    [Fact]
    public void Compile_sort_emits_quoted_column_with_direction()
    {
        var fragment = PagedSqlBuilder.CompileSort(
            new SortClause { Field = "Name", Direction = SortDirection.Descending },
            Build());
        fragment.Sql.Should().Be("\"name\" DESC");
    }

    [Fact]
    public void Build_select_assembles_filter_sort_pagination()
    {
        var meta = Build();
        var filter = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Name", Operator = FilterOperator.Equals, Value = "x" },
            meta, 0);
        var sort = PagedSqlBuilder.CompileSort(
            new SortClause { Field = "Name", Direction = SortDirection.Ascending },
            meta);

        var sql = PagedSqlBuilder.BuildSelectIds(
            meta, new[] { filter }, new[] { sort }, offset: 20, fetch: 10, candidateIds: null, includeCount: true).Sql;

        sql.Should().Contain("SELECT \"id\"");
        sql.Should().Contain("COUNT(*) OVER() AS total_count");
        sql.Should().Contain("WHERE \"name\" = @p0");
        sql.Should().Contain("ORDER BY \"name\" ASC, \"id\" ASC");
        sql.Should().Contain("LIMIT 10 OFFSET 20");
    }

    [Fact]
    public void BuildSelectIds_without_count_fetches_one_extra()
    {
        var sql = PagedSqlBuilder.BuildSelectIds(
            Build(), [], [], offset: 4, fetch: 3, candidateIds: null, includeCount: false).Sql;

        sql.Should().NotContain("total_count");
        sql.TrimEnd().Should().EndWith("LIMIT 3 OFFSET 4");
    }

    [Fact]
    public void Build_select_with_candidate_ids_adds_any_predicate()
    {
        var meta = Build();
        var sql = PagedSqlBuilder.BuildSelectIds(
            meta, [], [], offset: 0, fetch: 25,
            candidateIds: new object[] { Guid.NewGuid() }, includeCount: true).Sql;

        sql.Should().Contain("\"id\" = ANY(@candidate_ids)");
    }

    [Fact]
    public void Compile_filter_rejects_field_not_marked_filterable()
    {
        var unmarked = new FilterClause { Field = "Hidden", Operator = FilterOperator.Equals, Value = "x" };
        Action act = () => PagedSqlBuilder.CompileFilter(unmarked, Build(), 0);
        var ex = act.Should().Throw<FerretQueryException>().Which;
        ex.Field.Should().Be("Hidden");
        ex.Reason.Should().Contain("not filterable");
    }

    [Fact]
    public void Caller_faults_speak_wire_terms_and_carry_parameter_and_kind()
    {
        var meta = Build();
        (Action Act, string Parameter, FerretFaultKind Kind, string? Value)[] faults =
        [
            (() => PagedSqlBuilder.CompileFilter(Filters.Eq("Hidden", "x"), meta, 0), "filter", FerretFaultKind.NotFilterable, null),
            (() => PagedSqlBuilder.CompileSort(new SortClause { Field = "Count" }, meta), "sort", FerretFaultKind.NotSortable, null),
            (() => PagedSqlBuilder.CompileFilter(Filters.Eq("Count", "abc"), meta, 0), "filter", FerretFaultKind.InvalidValue, "abc"),
            (() => PagedSqlBuilder.CompileFilter(Filters.Eq("Colour", "Blue"), meta, 0), "filter", FerretFaultKind.InvalidValue, "Blue"),
            (() => PagedSqlBuilder.CompileFilter(
                new FilterClause { Field = "Tag", Operator = FilterOperator.GreaterThan, Value = "x" }, meta, 0),
                "filter", FerretFaultKind.OperatorNotAllowed, "gt"),
        ];
        foreach (var (act, parameter, kind, value) in faults)
        {
            var ex = act.Should().Throw<FerretQueryException>().Which;
            (ex.Parameter, ex.Kind, ex.Fault.Value).Should().Be((parameter, kind, value));
            // #56: no table name, and no CLR type or enum member names.
            ex.Message.Should().NotContain(meta.TableName);
            ex.Message.Should().NotContainAny("Int32", "GreaterThan");
        }
    }

    [Fact]
    public void Trusted_clause_skips_filterable_check()
    {
        var fragment = PagedSqlBuilder.CompileFilters(
            [Filters.Eq("Name", "alpha")], [Filters.IsNull("DeletedAt")], Build(), parameterIndex: 0);

        // Trusted (base-filter) clauses are ANDed after the caller's.
        fragment!.Value.Sql.Should().Be("\"name\" = @p0 AND \"deleted_at\" IS NULL");
        fragment.Value.Parameters.Should().Equal("alpha");
    }

    [Fact]
    public void Untrusted_clause_on_unfilterable_field_still_throws()
    {
        Action act = () => PagedSqlBuilder.CompileFilters([Filters.IsNull("DeletedAt")], [], Build());
        act.Should().Throw<FerretQueryException>().Which.Reason.Should().Contain("not filterable");
    }

    [Fact]
    public void Server_clause_on_unfilterable_field_throws_InvalidOperationException()
    {
        Action act = () => PagedSqlBuilder.CompileFilter(Filters.IsNull("DeletedAt"), Build(), 0, fromWire: false);
        act.Should().Throw<InvalidOperationException>().Which.Should().NotBeAssignableTo<ArgumentException>();
    }

    [Fact]
    public void Operator_not_allowed_throws_FerretQueryException()
    {
        Action act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Tag", Operator = FilterOperator.GreaterThan, Value = "x" }, Build(), 0);
        var ex = act.Should().Throw<FerretQueryException>().Which;
        ex.Field.Should().Be("Tag");
        ex.Reason.Should().Be("operator 'gt' not allowed");
    }

    [Fact]
    public void Non_sortable_field_throws_FerretQueryException()
    {
        Action act = () => PagedSqlBuilder.CompileSort(new SortClause { Field = "Count", Direction = SortDirection.Ascending }, Build());
        var ex = act.Should().Throw<FerretQueryException>().Which;
        ex.Field.Should().Be("Count");
        ex.Reason.Should().Contain("not sortable");
    }

    [Theory]
    [InlineData("Ref", "not-a-guid")]
    [InlineData("Count", "abc")]
    [InlineData("Count", "99999999999")]
    [InlineData("Flag", "maybe")]
    public void Bad_filter_value_throws_FerretQueryException(string field, string raw)
    {
        Action act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = field, Operator = FilterOperator.Equals, Value = raw }, Build(), 0);
        var ex = act.Should().Throw<FerretQueryException>().Which;
        ex.Field.Should().Be(field);
        ex.Reason.Should().Contain(raw);
    }

    [Fact]
    public void Bad_value_in_list_throws_FerretQueryException()
    {
        Action act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Count", Operator = FilterOperator.In, Value = "1,x" }, Build(), 0);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("Count");
    }

    [Fact]
    public void DateTimeOffset_filter_value_converts()
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Seen", Operator = FilterOperator.Equals, Value = "2026-01-01T00:00:00Z" }, Build(), 0);
        f.Parameters.Should().ContainSingle().Which.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void DateTimeOffset_filter_value_with_offset_is_normalised_to_utc()
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Seen", Operator = FilterOperator.Equals, Value = "2026-01-01T02:00:00+02:00" }, Build(), 0);
        var v = f.Parameters.Should().ContainSingle().Which.Should().BeOfType<DateTimeOffset>().Subject;
        v.Offset.Should().Be(TimeSpan.Zero);
        v.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z", "2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T02:00:00+02:00", "2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00", "2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00.5", "2026-01-01T00:00:00.5Z")]
    public void DateTime_filter_value_is_utc_text(string raw, string expected)
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Stamp", Operator = FilterOperator.Equals, Value = raw }, Build(), 0);
        f.Parameters.Should().ContainSingle().Which.Should().Be(new UtcTimestampText(expected));
    }

    [Fact]
    public void DateTime_in_list_expands_to_one_parameter_per_value()
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Stamp", Operator = FilterOperator.In, Value = "2026-01-01T00:00:00,2026-01-02T02:00:00+02:00" }, Build(), 3);
        f.Sql.Should().Be("\"stamp\" IN (@p3, @p4)");
        f.Parameters.Should().Equal(new UtcTimestampText("2026-01-01T00:00:00Z"), new UtcTimestampText("2026-01-02T00:00:00Z"));
    }

    [Fact]
    public void Trusted_bad_value_stays_InvalidOperationException()
    {
        Action act = () => PagedSqlBuilder.CompileFilters(
            [], [new FilterClause { Field = "Count", Operator = FilterOperator.Equals, Value = "abc" }], Build());
        act.Should().Throw<InvalidOperationException>().Which.Should().NotBeAssignableTo<ArgumentException>();
    }

    private static EntityMetadata BuildComposite()
    {
        var key = new[]
        {
            new KeyPart { PropertyName = "TenantId", ColumnName = "tenant_id", ClrType = typeof(Guid) },
            new KeyPart { PropertyName = "Sku", ColumnName = "sku", ClrType = typeof(string) },
        };
        return new EntityMetadata
        {
            TableName = "items",
            Key = key,
            QuotedTable = "\"items\"",
            ColumnByPropertyName = new Dictionary<string, string>
            {
                ["TenantId"] = "tenant_id",
                ["Sku"] = "sku",
                ["Name"] = "name",
            },
            ClrTypeByPropertyName = new Dictionary<string, Type>
            {
                ["TenantId"] = typeof(Guid),
                ["Sku"] = typeof(string),
                ["Name"] = typeof(string),
            },
            Filterable = new Dictionary<string, FilterableAttribute>(),
            Sortable = new HashSet<string> { "TenantId", "Sku", "Name" },
            Dialect = new PostgresDialect(),
        };
    }

    [Fact]
    public void EnsureTiebreaker_appends_all_composite_key_columns()
    {
        var meta = BuildComposite();
        var sort = new[]
        {
            new SortClause { Field = "Name", Direction = SortDirection.Descending },
        };

        var result = PagedSqlBuilder.EnsureTiebreaker(meta, sort);

        result.Select(s => s.Field).Should().Equal("Name", "TenantId", "Sku");
        result.Select(s => s.Direction).Should().Equal(
            SortDirection.Descending, SortDirection.Descending, SortDirection.Descending);
    }

    [Fact]
    public void EnsureTiebreaker_skips_key_column_already_trailing()
    {
        var meta = BuildComposite();
        var sort = new[]
        {
            new SortClause { Field = "Name", Direction = SortDirection.Ascending },
            new SortClause { Field = "TenantId", Direction = SortDirection.Ascending },
        };

        var result = PagedSqlBuilder.EnsureTiebreaker(meta, sort);

        result.Select(s => s.Field).Should().Equal("Name", "TenantId", "Sku");
    }

    [Fact]
    public void EnsureTiebreaker_single_key_unchanged()
    {
        var meta = Build();
        var sort = new[]
        {
            new SortClause { Field = "Name", Direction = SortDirection.Descending },
        };

        var result = PagedSqlBuilder.EnsureTiebreaker(meta, sort);

        result.Select(s => s.Field).Should().Equal("Name", "Id");
        result[^1].Direction.Should().Be(SortDirection.Descending);

        var alreadyTrailing = new[] { new SortClause { Field = "Id", Direction = SortDirection.Ascending } };
        PagedSqlBuilder.EnsureTiebreaker(meta, alreadyTrailing).Should().BeSameAs(alreadyTrailing);
    }

    [Fact]
    public void Enum_filter_accepts_member_names_case_insensitively()
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Colour", Operator = FilterOperator.Equals, Value = "green" }, Build(), 0);
        f.Parameters.Should().ContainSingle().Which.Should().Be(Colour.Green);
    }

    [Theory]
    [InlineData(FilterOperator.Equals, "2")]
    [InlineData(FilterOperator.Equals, "99")]
    [InlineData(FilterOperator.Equals, "-1")]
    [InlineData(FilterOperator.Equals, "Red,Green")]
    [InlineData(FilterOperator.In, "Red,2")]
    public void Enum_filter_rejects_anything_but_a_member_name(FilterOperator op, string value)
    {
        var act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Colour", Operator = op, Value = value }, Build(), 0);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("Colour");
    }

    [Theory]
    [InlineData("Read", Perms.Read)]
    [InlineData("read, WRITE", Perms.Read | Perms.Write)]
    [InlineData("Read,Write,Exec", Perms.Read | Perms.Write | Perms.Exec)]
    public void Flags_enum_filter_accepts_a_combo_of_defined_names(string value, Perms expected)
    {
        var f = PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Perm", Operator = FilterOperator.Equals, Value = value }, Build(), 0);
        f.Parameters.Should().ContainSingle().Which.Should().Be(expected);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("8")]
    [InlineData("Read,8")]
    [InlineData("Read,Nope")]
    [InlineData("Read,")]
    public void Flags_enum_filter_rejects_numbers_and_undefined_parts(string value)
    {
        var act = () => PagedSqlBuilder.CompileFilter(
            new FilterClause { Field = "Perm", Operator = FilterOperator.Equals, Value = value }, Build(), 0);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("Perm");
    }

    private static EntityMetadata BuildNullable() => new()
    {
        TableName = "t",
        Key = [new KeyPart { PropertyName = "Id", ColumnName = "id", ClrType = typeof(Guid) }],
        QuotedTable = "\"t\"",
        ColumnByPropertyName = new Dictionary<string, string>
        {
            ["Id"] = "id", ["Due"] = "due", ["Label"] = "label", ["Score"] = "score", ["Name"] = "name",
        },
        ClrTypeByPropertyName = new Dictionary<string, Type> { ["Id"] = typeof(Guid) },
        Filterable = new Dictionary<string, FilterableAttribute>(),
        Sortable = new HashSet<string> { "Due", "Label", "Score", "Name" },
        NullableSortable = new Dictionary<string, Ferret.Abstractions.Attributes.Nulls>
        {
            ["Due"] = Ferret.Abstractions.Attributes.Nulls.Last,
            ["Label"] = Ferret.Abstractions.Attributes.Nulls.First,
            ["Score"] = Ferret.Abstractions.Attributes.Nulls.Unspecified,
        },
        Dialect = new PostgresDialect(),
    };

    private static SortClause Asc(string f) => new() { Field = f, Direction = SortDirection.Ascending };
    private static SortClause Desc(string f) => new() { Field = f, Direction = SortDirection.Descending };

    [Fact]
    public void CompileSort_appends_declared_null_placement()
    {
        var meta = BuildNullable();
        PagedSqlBuilder.CompileSort(Desc("Due"), meta).Sql.Should().Be("\"due\" DESC NULLS LAST");
        PagedSqlBuilder.CompileSort(Asc("Label"), meta).Sql.Should().Be("\"label\" ASC NULLS FIRST");
        PagedSqlBuilder.CompileSort(Asc("Score"), meta).Sql.Should().Be("\"score\" ASC");
    }

    [Fact]
    public void ValidateCursorSort_refuses_undeclared_and_second_nullable_column()
    {
        var meta = BuildNullable();
        var ex = FluentActions.Invoking(() => PagedSqlBuilder.ValidateCursorSort(meta, [Asc("Score")]))
            .Should().Throw<FerretQueryException>().Which;
        ex.Fault.Should().Be(new FerretFault("sort", "Score", FerretFaultKind.NotCursorSortable, null, "cannot order a cursor page"));
        FluentActions.Invoking(() => PagedSqlBuilder.ValidateCursorSort(meta, [Asc("Due"), Asc("Label")]))
            .Should().Throw<FerretQueryException>().Which.Fault.Field.Should().Be("Label");
        FluentActions.Invoking(() => PagedSqlBuilder.ValidateCursorSort(meta, [Asc("Due"), Asc("Name")]))
            .Should().NotThrow();
    }
}
