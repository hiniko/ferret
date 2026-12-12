using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Abstractions.Querying;
using Ferret.Core.Configuration;
using Ferret.Core.Engine;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public class BaseFilterResolverTests
{
    private sealed class Plain { public DateTime? DeletedAt { get; set; } }

    [BaseFilter("SoftDelete", nameof(DeletedAt), FilterOperator.IsNull)]
    private sealed class Attributed { public DateTime? DeletedAt { get; set; } }

    private sealed class Flagged { public bool IsDeleted { get; set; } }

    private sealed class Custom : IFerretBaseFilterProvider
    {
        public IEnumerable<BaseFilter> GetBaseFilters(Type entityType) =>
            [new BaseFilter("Tenant", [Filters.Eq("TenantId", 7)])];
    }

    private static BaseFilterResolver Resolver(BaseFilterOptions o, params IFerretBaseFilterProvider[] extra) =>
        new([new AttributeBaseFilterProvider(), new SoftDeleteConventionProvider(o), .. extra], o);

    [Fact]
    public void Identical_clause_from_attribute_and_convention_is_kept_once() =>
        Resolver(new BaseFilterOptions().SoftDelete("DeletedAt", SoftDeleteKind.NullTimestamp))
            .Resolve(typeof(Attributed)).Should().ContainSingle()
            .Which.Clauses.Should().ContainSingle();

    [Fact]
    public void Different_clauses_under_one_name_are_both_kept() =>
        Resolver(new BaseFilterOptions(), new SameNameProvider()).Resolve(typeof(Attributed))
            .Should().ContainSingle().Which.Clauses
            .Select(c => c.Field).Should().BeEquivalentTo("DeletedAt", "Other");

    private sealed class SameNameProvider : IFerretBaseFilterProvider
    {
        public IEnumerable<BaseFilter> GetBaseFilters(Type entityType) =>
            [new BaseFilter("SoftDelete", [Filters.Eq("Other", 1)])];
    }

    [Fact]
    public void Attribute_provider_caches_per_type()
    {
        var p = new AttributeBaseFilterProvider();
        ((object)p.GetBaseFilters(typeof(Attributed))).Should().BeSameAs(p.GetBaseFilters(typeof(Attributed)));
    }

    [Fact]
    public void Nothing_declared_resolves_nothing() =>
        Resolver(new BaseFilterOptions()).Resolve(typeof(Plain)).Should().BeEmpty();

    [Fact]
    public void Attribute_declares_named_filter()
    {
        var r = Resolver(new BaseFilterOptions()).Resolve(typeof(Attributed)).Should().ContainSingle().Subject;
        r.Name.Should().Be("SoftDelete");
        r.Clauses.Should().ContainSingle().Which.Should().Be(Filters.IsNull("DeletedAt"));
    }

    [Fact]
    public void SoftDelete_convention_NullTimestamp_applies_only_to_types_with_the_property()
    {
        var res = Resolver(new BaseFilterOptions().SoftDelete("DeletedAt", SoftDeleteKind.NullTimestamp));
        res.Resolve(typeof(Plain)).Should().ContainSingle().Which.Clauses.Should().Equal(Filters.IsNull("DeletedAt"));
        res.Resolve(typeof(Flagged)).Should().BeEmpty();
    }

    [Fact]
    public void SoftDelete_convention_FalseFlag_emits_eq_false()
    {
        var f = Resolver(new BaseFilterOptions().SoftDelete("IsDeleted", SoftDeleteKind.FalseFlag))
            .Resolve(typeof(Flagged)).Should().ContainSingle().Subject;
        f.Clauses.Should().ContainSingle().Which.Value.Should().Be("false");
        f.Clauses[0].Operator.Should().Be(FilterOperator.Equals);
    }

    [Fact]
    public void App_wide_Disable_removes_by_name() =>
        Resolver(new BaseFilterOptions().Disable("SoftDelete")).Resolve(typeof(Attributed)).Should().BeEmpty();

    [Fact]
    public void Query_disabled_removes_by_name_and_is_ordinal()
    {
        var res = Resolver(new BaseFilterOptions());
        res.Resolve(typeof(Attributed), ["SoftDelete"]).Should().BeEmpty();
        res.Resolve(typeof(Attributed), ["softdelete"]).Should().ContainSingle();
    }

    [Fact]
    public void Custom_provider_is_merged() =>
        Resolver(new BaseFilterOptions(), new Custom()).Resolve(typeof(Attributed))
            .Select(f => f.Name).Should().BeEquivalentTo("SoftDelete", "Tenant");
}
