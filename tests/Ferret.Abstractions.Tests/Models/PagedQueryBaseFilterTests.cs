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
}
