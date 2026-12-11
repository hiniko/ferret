using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Ferret.Abstractions.Tests.Models;

public class PagedQueryBaseFilterTests
{
    private sealed class E { }

    [Fact]
    public void DisabledBaseFilters_defaults_empty()
    {
        new PagedQuery<E, Guid>().DisabledBaseFilters.Should().BeEmpty();
        new MultiSearchQuery { Search = "x", Entities = [] }.DisabledBaseFilters.Should().BeEmpty();
    }

    // An app that binds the query straight from a request body must not let a caller bypass a base filter.
    [Theory]
    [InlineData("disabledBaseFilters")]
    [InlineData("DisabledBaseFilters")]
    public void DisabledBaseFilters_is_never_deserialised(string name)
    {
        foreach (var opts in new[] { JsonSerializerOptions.Default, JsonSerializerOptions.Web })
        {
            JsonSerializer.Deserialize<PagedQuery<E, Guid>>($$"""{"{{name}}":["SoftDelete"]}""", opts)!
                .DisabledBaseFilters.Should().BeEmpty();
            JsonSerializer.Deserialize<MultiSearchQuery>($$"""{"search":"x","Search":"x","entities":[],"Entities":[],"{{name}}":["SoftDelete"]}""", opts)!
                .DisabledBaseFilters.Should().BeEmpty();
        }
    }

    // AuthoritativeFilter (and multi-search entity Filters) compile trusted: no [Filterable] check.
    // A body-bound query must not let a caller inject one (e.g. a range probe on a hidden column).
    [Theory]
    [InlineData("authoritativeFilter")]
    [InlineData("AuthoritativeFilter")]
    public void AuthoritativeFilter_is_never_deserialised(string name)
    {
        foreach (var opts in new[] { JsonSerializerOptions.Default, JsonSerializerOptions.Web })
        {
            JsonSerializer.Deserialize<PagedQuery<E, Guid>>(
                    $$"""{"{{name}}":[{"field":"PasswordHash","Field":"PasswordHash","operator":2,"value":"m"}]}""", opts)!
                .AuthoritativeFilter.Should().BeEmpty();
        }
    }

    [Fact]
    public void MultiSearch_entity_Filters_is_not_a_json_property()
    {
        // MultiSearchEntityDefinition carries Type/LambdaExpression, so STJ cannot round-trip it;
        // assert on the contract instead of a payload.
        foreach (var opts in new[] { JsonSerializerOptions.Default, JsonSerializerOptions.Web })
        {
            var filters = opts.GetTypeInfo(typeof(MultiSearchEntityDefinition)).Properties
                .Where(p => p.Name.Equals(nameof(MultiSearchEntityDefinition.Filters), StringComparison.OrdinalIgnoreCase));
            filters.Should().OnlyContain(p => p.Set == null, "an ignored property is never written from JSON");
        }
    }
}
