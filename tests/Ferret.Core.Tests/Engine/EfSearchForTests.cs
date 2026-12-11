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
}
