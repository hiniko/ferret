using System.Reflection;
using Ferret.Abstractions;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public sealed class FerretEngineCompositeKeyTests
{
    [SearchableEntity(KeyProperties = new[] { "TenantId", "OrderId" })]
    private sealed class CompositeKeyEntity
    {
        public Guid TenantId { get; init; }
        public long OrderId { get; init; }
        public string Name { get; init; } = "";
        [Sortable(Nulls = Nulls.Last)] public int? Rank { get; init; }
    }

    [SearchableEntity]
    private sealed class SingleKeyEntity
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = "";
    }

    private static EntityModel Model<T>() =>
        EntityModelBuilder.Build(typeof(T), new SnakeCaseNamingStrategy());

    private static EntityMetadata Meta<T>() =>
        EntityMetadata.From(Model<T>(), new PostgresDialect());

    [Fact]
    public void EncodeAnchor_writes_both_primary_key_parts_for_composite_key()
    {
        var model = Model<CompositeKeyEntity>();
        var tenant = Guid.NewGuid();
        var row = new CompositeKeyEntity { TenantId = tenant, OrderId = 42, Name = "x" };

        var keyProps = model.Key
            .Select(k => (typeof(CompositeKeyEntity).GetProperty(k.PropertyName)!, k.ClrType))
            .ToList();

        var token = FerretEngine.EncodeAnchor(row, sortFieldProps: [], keyProps, fingerprint: "fp");

        var payload = CursorToken.Decode(token);
        payload.PrimaryKeys.Should().HaveCount(2);
        payload.PrimaryKeys[0].Should().Be(tenant.ToString("N"));
        payload.PrimaryKeys[1].Should().Be("42");
        payload.Fingerprint.Should().Be("fp");
    }

    [Fact]
    public void EncodeAnchor_round_trips_through_BuildCursorPage_for_composite_key()
    {
        var model = Model<CompositeKeyEntity>();
        var meta = Meta<CompositeKeyEntity>();
        var tenant = Guid.NewGuid();
        var row = new CompositeKeyEntity { TenantId = tenant, OrderId = 7, Name = "x" };

        var keyProps = model.Key
            .Select(k => (typeof(CompositeKeyEntity).GetProperty(k.PropertyName)!, k.ClrType))
            .ToList();

        var token = FerretEngine.EncodeAnchor(row, sortFieldProps: [], keyProps, fingerprint: "fp");
        var payload = CursorToken.Decode(token);

        var sort = PagedSqlBuilder.EnsureTiebreaker(meta, []);
        var page = PagedSqlBuilder.BuildCursorPage(
            meta, null, sort, payload, CursorDirection.Forward, fetch: 6);

        page.Parameters.Should().Equal(tenant, 7L);
        page.Sql.Should().Contain("(\"tenant_id\", \"order_id\") > (@p0, @p1)");
    }

    [Fact]
    public void EncodeAnchor_round_trips_a_null_sort_value_as_null()
    {
        var model = Model<CompositeKeyEntity>();
        var meta = Meta<CompositeKeyEntity>();
        var row = new CompositeKeyEntity { TenantId = Guid.NewGuid(), OrderId = 7, Rank = null };
        var keyProps = model.Key
            .Select(k => (typeof(CompositeKeyEntity).GetProperty(k.PropertyName)!, k.ClrType))
            .ToList();

        var token = FerretEngine.EncodeAnchor(
            row, [typeof(CompositeKeyEntity).GetProperty(nameof(CompositeKeyEntity.Rank))!], keyProps, "fp");
        var payload = CursorToken.Decode(token);
        payload.SortKeys.Should().Equal([null]);

        var sort = PagedSqlBuilder.EnsureTiebreaker(meta,
            [new SortClause { Field = nameof(CompositeKeyEntity.Rank), Direction = SortDirection.Ascending }]);
        var page = PagedSqlBuilder.BuildCursorPage(meta, null, sort, payload, CursorDirection.Forward, fetch: 6);

        // Review Focus 4: the NULL range's suffix row-value covers every key part.
        page.Sql.Should().Contain("\"rank\" IS NULL AND (\"tenant_id\", \"order_id\") > (@p0, @p1)");
        page.Parameters.Should().Equal(row.TenantId, 7L);
    }

    [Fact]
    public void BuildHydrationSql_single_key_uses_any_fast_path()
    {
        var meta = Meta<SingleKeyEntity>();

        var sql = FerretEngine.BuildHydrationSql(meta);

        sql.Should().Be("SELECT * FROM \"single_key_entities\" WHERE \"id\" = ANY({0})");
    }

    [Fact]
    public void BuildHydrationSql_composite_key_matches_all_columns_via_unnest_tuple()
    {
        var meta = Meta<CompositeKeyEntity>();

        var sql = FerretEngine.BuildHydrationSql(meta);

        sql.Should().Contain("(\"tenant_id\", \"order_id\")");
        sql.Should().Contain("unnest({0}, {1})");
        sql.Should().Contain("FROM \"composite_key_entities\"");
    }
}
