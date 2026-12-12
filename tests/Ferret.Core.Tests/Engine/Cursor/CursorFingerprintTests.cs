using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Core.Sql;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine.Cursor;

public class CursorFingerprintTests
{
    [Fact]
    public void Same_inputs_produce_same_fingerprint()
    {
        var a = CursorFingerprint.Compute("products",
            sort: [new SortClause { Field = "Name", Direction = SortDirection.Ascending }],
            filter: [new FilterClause { Field = "Category", Operator = FilterOperator.Equals, Value = "tools" }],
            keyColumns: ["Id"]);
        var b = CursorFingerprint.Compute("products",
            sort: [new SortClause { Field = "Name", Direction = SortDirection.Ascending }],
            filter: [new FilterClause { Field = "Category", Operator = FilterOperator.Equals, Value = "tools" }],
            keyColumns: ["Id"]);
        a.Should().Be(b);
    }

    [Fact]
    public void Filter_value_changes_fingerprint()
    {
        string Fp(string v) => CursorFingerprint.Compute("products", sort: [],
            filter: [new FilterClause { Field = "TenantId", Operator = FilterOperator.Equals, Value = v }],
            keyColumns: ["Id"]);

        Fp("A").Should().NotBe(Fp("B"));
        Fp("A").Should().Be(Fp("A"));
    }

    [Fact]
    public void Different_table_changes_fingerprint()
    {
        var a = CursorFingerprint.Compute("products", sort: [], filter: [], keyColumns: ["Id"]);
        var b = CursorFingerprint.Compute("orders", sort: [], filter: [], keyColumns: ["Id"]);
        a.Should().NotBe(b);
    }

    [Fact]
    public void Different_sort_changes_fingerprint()
    {
        var a = CursorFingerprint.Compute("products",
            sort: [new SortClause { Field = "Name", Direction = SortDirection.Ascending }],
            filter: [],
            keyColumns: ["Id"]);
        var b = CursorFingerprint.Compute("products",
            sort: [new SortClause { Field = "Name", Direction = SortDirection.Descending }],
            filter: [],
            keyColumns: ["Id"]);
        a.Should().NotBe(b);
    }

    [Fact]
    public void Fingerprint_is_16_lowercase_hex_chars()
    {
        var fp = CursorFingerprint.Compute("products", sort: [], filter: [], keyColumns: ["Id"]);
        fp.Should().MatchRegex("^[0-9a-f]{16}$");
    }

    [Fact]
    public void Differs_when_key_columns_change()
    {
        var a = CursorFingerprint.Compute("orders", sort: [], filter: [],
            keyColumns: ["OrderId"]);
        var b = CursorFingerprint.Compute("orders", sort: [], filter: [],
            keyColumns: ["OrderId", "LineId"]);
        a.Should().NotBe(b);
    }

    [Fact]
    public void Stable_for_same_key_shape()
    {
        var a = CursorFingerprint.Compute("orders", sort: [], filter: [],
            keyColumns: ["OrderId", "LineId"]);
        var b = CursorFingerprint.Compute("orders", sort: [], filter: [],
            keyColumns: ["OrderId", "LineId"]);
        a.Should().Be(b);
    }

    private sealed class Row
    {
        public int Id { get; init; }
        [Sortable] public int Rank { get; init; }
        [Sortable(Nulls = Nulls.Last)] public int? Due { get; init; }
    }

    private sealed class RowFirst
    {
        public int Id { get; init; }
        [Sortable] public int Rank { get; init; }
        [Sortable(Nulls = Nulls.First)] public int? Due { get; init; }
    }

    private static EntityMetadata Meta<T>() where T : class =>
        EntityMetadata.From(EntityRegistry.Build([typeof(T)], new SnakeCaseNamingStrategy()).Get<T>(), new PostgresDialect());

    private static IReadOnlyList<SortClause> By(string field) => [new SortClause { Field = field, Direction = SortDirection.Ascending }];

    [Fact]
    public void Non_null_sort_keeps_the_0_4_0_fingerprint()
    {
        var meta = Meta<Row>();
        CursorFingerprint.For(meta, By("Rank"), [], null).Should().Be(
            CursorFingerprint.Compute(meta.TableName, By("Rank"), [], [.. meta.Key.Select(k => k.ColumnName)]));
        CursorFingerprint.For(meta, By("Rank"), [], "q").Should().Be(
            CursorFingerprint.Compute(meta.TableName, By("Rank"), [], [.. meta.Key.Select(k => k.ColumnName)], "q"));
    }

    [Fact]
    public void Nullable_sort_fingerprint_depends_on_declared_placement()
    {
        var last = CursorFingerprint.For(Meta<Row>(), By("Due"), [], null);
        last.Should().NotBe(CursorFingerprint.For(Meta<RowFirst>(), By("Due"), [], null));
        last.Should().NotBe(CursorFingerprint.Compute("row", By("Due"), [], ["id"]));
    }
}
