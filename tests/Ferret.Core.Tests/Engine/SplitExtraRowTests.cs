using Ferret.Core.Engine;
using FluentAssertions;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public class SplitExtraRowTests
{
    [Fact]
    public void Extra_row_is_dropped_and_reported()
    {
        var (page, hasMore) = FerretEngine.SplitExtraRow([1, 2, 3], 2);
        page.Should().Equal(1, 2);
        hasMore.Should().BeTrue();
    }

    [Fact]
    public void Exactly_limit_rows_has_no_more()
    {
        var (page, hasMore) = FerretEngine.SplitExtraRow([1, 2], 2);
        page.Should().Equal(1, 2);
        hasMore.Should().BeFalse();
    }

    [Fact]
    public void Empty_has_no_more()
    {
        var (page, hasMore) = FerretEngine.SplitExtraRow(new List<int>(), 2);
        page.Should().BeEmpty();
        hasMore.Should().BeFalse();
    }
}
