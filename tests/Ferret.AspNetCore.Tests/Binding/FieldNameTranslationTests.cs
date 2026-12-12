using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.AspNetCore.Binding;
using Ferret.AspNetCore.FieldNames;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Ferret.AspNetCore.Tests.Binding;

public class FieldNameTranslationTests
{
    private static readonly PaginationDefaults Defaults = new(25, 100);

    private static IQueryCollection Qs(string qs) =>
        new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(qs));

    private static PagedQuery<Campaign, Guid> Bind(string qs, IFerretFieldNameResolver names) =>
        QueryStringQueryBinder.BindOffset(Qs(qs), names).ToPagedQuery<Campaign, Guid>(Defaults);

    [Fact]
    public void Snake_case_filter_and_sort_bind_to_clr_fields()
    {
        var q = Bind("filter=campaign_type:eq:x&sort=created_at:desc&fields=display_name", FerretFieldNames.SnakeCase);
        q.Filter[0].Field.Should().Be("CampaignType");
        q.Sort[0].Field.Should().Be("CreatedAt");
        q.Sort[0].Direction.Should().Be(SortDirection.Descending);
        q.SearchFields.Should().Equal("DisplayName");
    }

    [Fact]
    public void Translator_cache_is_per_resolver()
    {
        foreach (var (first, second, wire1, wire2) in new[]
        {
            (FerretFieldNames.Identity, FerretFieldNames.SnakeCase, "CampaignType", "campaign_type"),
            (FerretFieldNames.SnakeCase, FerretFieldNames.Identity, "campaign_type", "CampaignType"),
        })
        {
            FieldNameTranslator.TryMap<Campaign>(first, wire1).Should().Be("CampaignType");
            FieldNameTranslator.TryMap<Campaign>(second, wire2).Should().Be("CampaignType");
        }
    }

    [Fact]
    public void Identity_keeps_clr_names()
        => Bind("filter=CampaignType:eq:x", FerretFieldNames.Identity).Filter[0].Field.Should().Be("CampaignType");

    [Fact]
    public void Snake_case_rejects_clr_cased_field()
    {
        var act = () => Bind("filter=CampaignType:eq:x", FerretFieldNames.SnakeCase);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("CampaignType");
    }

    [Fact]
    public void Unknown_sort_field_throws()
    {
        var act = () => Bind("sort=nope", FerretFieldNames.SnakeCase);
        act.Should().Throw<FerretQueryException>().Which.Field.Should().Be("nope");
    }

    [Fact]
    public void Unmatched_search_field_passes_through()
        => Bind("fields=tags.name", FerretFieldNames.SnakeCase).SearchFields.Should().Equal("tags.name");

    [Fact]
    public void Authoritative_filters_are_not_translated()
    {
        var auth = new[] { new FilterClause { Field = "CampaignType", Operator = FilterOperator.Equals, Value = "x" } };
        var q = QueryStringQueryBinder.BindOffset(Qs(""), FerretFieldNames.SnakeCase)
            .ToPagedQuery<Campaign, Guid>(Defaults, auth);
        q.AuthoritativeFilter[0].Field.Should().Be("CampaignType");
    }

    [Fact]
    public void Bad_operator_echoes_the_wire_field_as_sent()
    {
        var act = () => Bind("filter=CampaignType:like:x", FerretFieldNames.SnakeCase);
        var ex = act.Should().Throw<FerretQueryException>().Which;
        FerretProblems.WireFault(ex, FerretFieldNames.SnakeCase).Field.Should().Be("CampaignType");
    }

    [Fact]
    public void Translator_rejection_is_marked_as_wire_spelled()
    {
        var act = () => Bind("sort=nope", FerretFieldNames.SnakeCase);
        act.Should().Throw<FerretQueryException>().And.Should().BeOfType<FerretWireFieldException>();
    }

    [Fact]
    public void Cursor_path_translates_wire_names()
    {
        var q = QueryStringQueryBinder.BindCursor(
                Qs("filter=campaign_type:eq:x&sort=created_at"), FerretFieldNames.SnakeCase)
            .ToPagedQuery<Campaign, Guid>(Defaults);
        q.Filter[0].Field.Should().Be("CampaignType");
        q.Sort[0].Field.Should().Be("CreatedAt");
    }

    [Fact]
    public void Indexer_properties_are_not_field_candidates()
        => FieldNameTranslator.TryMap<Indexed>(FerretFieldNames.Identity, "Item").Should().BeNull();

    public sealed class Indexed
    {
        public string this[int i] => "";
    }

    public sealed class Campaign
    {
        public Guid Id { get; set; }
        [Filterable] public string CampaignType { get; set; } = "";
        [Sortable] public DateTimeOffset CreatedAt { get; set; }
        [Searchable] public string DisplayName { get; set; } = "";
    }
}
