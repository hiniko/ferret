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
}
