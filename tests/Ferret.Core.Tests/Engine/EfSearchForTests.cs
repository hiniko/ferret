using Ferret.Core.Engine;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public class EfSearchForTests
{
    [Theory]
    [InlineData(40, 0, 26, 40)]
    [InlineData(40, 50, 26, 76)]
    [InlineData(40, 5000, 26, 1000)]
    public void Covers_the_page_window_up_to_the_pgvector_cap(int ef, int offset, int fetch, int expected) =>
        FerretEngine.EfSearchFor(ef, offset, fetch).Should().Be(expected);

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(400)]
    public void Sorted_page_covers_the_fixed_window_not_the_page(int offset) =>
        // Window 300: every page of a sorted search reads the same 300 nearest rows.
        FerretEngine.EfSearchForPage(40, offset, 11, sortWindow: 300).Should().Be(300);

    [Fact]
    public void Unsorted_page_covers_the_page() =>
        FerretEngine.EfSearchForPage(40, 50, 26, sortWindow: null).Should().Be(76);
}
