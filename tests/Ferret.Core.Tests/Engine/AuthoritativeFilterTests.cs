using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Core.Engine;
using Ferret.Core.Sql;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

/// <summary>
/// Authoritative filters exist so a server-enforced restriction — tenant scoping, soft delete,
/// a permission boundary — cannot be widened or escaped by a caller-supplied filter. The
/// property under test is REPLACEMENT: a caller clause on an enforced field must not survive
/// alongside the server's, because two clauses on one field can only ever loosen the result set
/// or contradict it.
/// </summary>
public class AuthoritativeFilterTests
{
    [SearchableEntity(Table = "docs")]
    public sealed class Doc : ISearchableEntity<Guid>
    {
        public Guid Id { get; init; }
        [Searchable] public string Body { get; init; } = "";
        [Filterable] public Guid TenantId { get; init; }
        [Filterable] public bool IsDeleted { get; init; }
        [Filterable] public string Status { get; init; } = "";
        public Guid ParentId { get; init; }
    }

    private static readonly Guid Server = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Attacker = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>Runs the engine's entry-point merge rule.</summary>
    private static PagedQuery<Doc, Guid> Merge(
        IReadOnlyList<FilterClause> caller,
        IReadOnlyList<FilterClause> authoritative)
    {
        var query = new PagedQuery<Doc, Guid>
        {
            Search = "anything",
            Filter = caller,
            AuthoritativeFilter = authoritative,
        };
        return FerretEngine.ApplyAuthoritativeFilters(query);
    }

    [Fact]
    public void Caller_cannot_override_an_enforced_field()
    {
        var merged = Merge(
            caller: [Filters.Eq(nameof(Doc.TenantId), Attacker)],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        merged.Filter.Should().BeEmpty("the caller's clause is replaced, not added alongside");
        merged.AuthoritativeFilter.Should().ContainSingle().Which.Value.Should().Be(Server.ToString());
    }

    [Fact]
    public void Caller_filters_on_other_fields_survive()
    {
        var merged = Merge(
            caller: [Filters.Eq(nameof(Doc.Status), "open")],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        merged.Filter.Should().ContainSingle(f => f.Field == nameof(Doc.Status) && f.Value == "open");
        merged.AuthoritativeFilter.Should().ContainSingle(f => f.Field == nameof(Doc.TenantId) && f.Value == Server.ToString());
    }

    [Fact]
    public void Field_matching_is_case_insensitive()
    {
        // A caller sending "tenantid" must not slip past a server clause on "TenantId".
        var merged = Merge(
            caller: [Filters.Eq("tenantid", Attacker)],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        merged.Filter.Should().BeEmpty();
    }

    [Fact]
    public void Multiple_caller_clauses_on_an_enforced_field_are_all_dropped()
    {
        var merged = Merge(
            caller:
            [
                Filters.Eq(nameof(Doc.TenantId), Attacker),
                Filters.Neq(nameof(Doc.TenantId), Server),
            ],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        merged.Filter.Should().BeEmpty("every caller clause on an enforced field is removed");
    }

    [Fact]
    public void Authoritative_filter_stays_out_of_the_caller_filter()
    {
        var merged = Merge(
            caller: [],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        merged.Filter.Should().BeEmpty(
            "caller clauses compile with the [Filterable] check; server clauses travel separately, trusted");
        merged.AuthoritativeFilter.Should().ContainSingle();
    }

    [Fact]
    public void Enforced_filters_reach_the_pushed_down_sql()
    {
        var registry = EntityRegistry.Build([typeof(Doc)], new SnakeCaseNamingStrategy());
        var meta = EntityMetadata.From(registry.Get<Doc>(), new PostgresDialect());

        var merged = Merge(
            caller: [Filters.Eq(nameof(Doc.TenantId), Attacker)],
            authoritative: [Filters.Eq(nameof(Doc.TenantId), Server)]);

        var fragment = PagedSqlBuilder.CompileFilters(merged.Filter, merged.AuthoritativeFilter, meta, 0, "e", "f")!.Value;

        fragment.Sql.Should().Contain("tenant_id");
        fragment.Parameters.Should().ContainSingle();
        fragment.Parameters[0].Should().Be(Server, "the server's value is what reaches SQL, never the caller's");
    }

    [Fact]
    public void Trusted_clause_may_target_a_non_filterable_property()
    {
        var registry = EntityRegistry.Build([typeof(Doc)], new SnakeCaseNamingStrategy());
        var meta = EntityMetadata.From(registry.Get<Doc>(), new PostgresDialect());
        var parent = Filters.Eq(nameof(Doc.ParentId), Server);

        var fragment = PagedSqlBuilder.CompileFilters([], [parent], meta, 0, "e", "f")!.Value;
        fragment.Sql.Should().Contain("parent_id");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(Server);

        // The same clause from a caller is still a query fault (400).
        var act = () => PagedSqlBuilder.CompileFilters([parent], [], meta);
        act.Should().Throw<FerretQueryException>().WithMessage("*not filterable*");
    }

    [Fact]
    public void Values_are_parameterised_not_interpolated()
    {
        var registry = EntityRegistry.Build([typeof(Doc)], new SnakeCaseNamingStrategy());
        var meta = EntityMetadata.From(registry.Get<Doc>(), new PostgresDialect());

        var hostile = Filters.Eq(nameof(Doc.Status), "x'; DROP TABLE docs; --");
        var fragment = PagedSqlBuilder.CompileFilter(hostile, meta, 0, tableAlias: "e", parameterPrefix: "f");

        fragment.Sql.Should().NotContain("DROP TABLE");
        fragment.Parameters.Should().ContainSingle();
    }
}
